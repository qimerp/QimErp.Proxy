using System.Globalization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static class MobileLearningFunding
{
    public enum Operation { CourseRequests, Sponsorships, RequestSponsorship, Subscriptions, Payments }
    public sealed record Request(Operation Kind, JsonElement Body = default) : IRequest<Result<JsonElement>>;

    private const string Root = "api/hr/learning/";
    private static readonly string[] StudyFields =
        ["id", "code", "programmeName", "institution", "sponsoredAmount", "currencyCode", "startDate", "bondMonths", "status", "justification"];
    private static readonly string[] CourseFields =
        ["id", "code", "courseId", "courseTitle", "scope", "reason", "status", "decidedAt", "decisionNote", "created"];
    private static readonly string[] SubscriptionFields =
        ["id", "code", "professionalBodyName", "subscriptionType", "subscriptionYear", "amount", "currencyCode", "status", "paymentMethod", "paymentDate"];
    private static readonly string[] PaymentFields =
        ["id", "code", "courseTitle", "enrollmentCode", "requestType", "amount", "currencyCode", "status", "financeApprovalStatus", "paymentDate", "paymentReference"];

    public sealed class Handler(
        ILearningDownstreamClient learning,
        ICurrentEmployeeResolver employees,
        ICurrentUserService user,
        IHttpContextAccessor accessor) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken cancellationToken)
        {
            var validation = MobileCompanyContext.Validate(accessor.HttpContext, user);
            if (validation.IsFailure)
                return Result.WithFailure<JsonElement>(validation.Error!, validation.Message, validation.Code);

            if (validation.Data is not { IsAuthenticated: true } scope || string.IsNullOrWhiteSpace(user.GetUserId()))
                return Denied();

            if (accessor.HttpContext!.Request.Query.Count != 0)
                return Invalid();

            var employee = await employees.ResolveAsync(cancellationToken);
            if (employee is not Guid employeeId || employeeId == Guid.Empty)
                return Denied();

            Result<JsonElement> result;
            switch (request.Kind)
            {
                case Operation.CourseRequests:
                    if (!Only(request.Body, "page", "pageSize") ||
                        !ReadNumber(request.Body, "page", 1, out var page) || page < 1 ||
                        !ReadNumber(request.Body, "pageSize", 50, out var pageSize) || pageSize is < 1 or > 100 ||
                        page > int.MaxValue / pageSize)
                        return Invalid();
                    result = await learning.PostAsync(Root + "course-requests/my/page",
                        new { page, pageSize }, cancellationToken);
                    break;
                case Operation.RequestSponsorship:
                    if (!TryBuildStudy(request.Body, employeeId, out var study))
                        return Invalid();
                    result = await learning.PostAsync(Root + "sponsored-studies", study, cancellationToken);
                    break;
                case Operation.Sponsorships:
                    result = await learning.GetAsync(Root + "sponsored-studies/my", cancellationToken);
                    break;
                case Operation.Subscriptions:
                    result = await learning.GetAsync(Root + "subscriptions/my", cancellationToken);
                    break;
                case Operation.Payments:
                    result = await learning.GetAsync(Root + "payment-requests/my", cancellationToken);
                    break;
                default:
                    return Invalid();
            }

            if (result.IsFailure)
                return Result.WithFailure<JsonElement>(
                    new Error("Learning.FundingUnavailable", "The learning service could not complete this request."),
                    code: int.TryParse(result.Code, out var status) && status is >= 400 and <= 599 ? result.Code! : "502");

            return Project(result.Data, request.Kind, employeeId, scope);
        }
    }

    private static bool Only(JsonElement body, params string[] allowed)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return body.EnumerateObject().All(p => allowed.Contains(p.Name) && seen.Add(p.Name));
    }

    private static bool ReadNumber(JsonElement body, string key, int fallback, out int number)
    {
        number = fallback;
        return !body.TryGetProperty(key, out var value) ||
            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number));
    }

    private static string Text(JsonElement body, string key) =>
        body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : string.Empty;

    private static bool TryBuildStudy(JsonElement body, Guid employeeId, out object study)
    {
        study = null!;
        if (!Only(body, "programmeName", "institution", "sponsoredAmount", "currencyCode", "startDate", "bondMonths", "justification"))
            return false;

        var programmeName = Text(body, "programmeName");
        var institution = Text(body, "institution");
        var currencyCode = Text(body, "currencyCode").ToUpperInvariant();
        var justification = Text(body, "justification");
        if (programmeName.Length is 0 or > 300 || institution.Length is 0 or > 300 ||
            currencyCode.Length != 3 || !currencyCode.All(char.IsAsciiLetter) ||
            !body.TryGetProperty("sponsoredAmount", out var amount) || amount.ValueKind != JsonValueKind.Number ||
            !amount.TryGetDecimal(out var sponsoredAmount) || sponsoredAmount <= 0 ||
            !DateOnly.TryParseExact(Text(body, "startDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var startDate) ||
            startDate == default || !ReadNumber(body, "bondMonths", -1, out var bondMonths) || bondMonths < 0 ||
            (body.TryGetProperty("justification", out var reason) && reason.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
            return false;

        study = new { employeeId, programmeName, institution, sponsoredAmount, currencyCode, startDate, bondMonths, justification };
        return true;
    }

    private static Result<JsonElement> Project(JsonElement raw, Operation kind, Guid employeeId, MobileEffectiveContext scope)
    {
        if (kind == Operation.RequestSponsorship)
        {
            if (!Owned(raw, "employeeId", employeeId, scope))
                return Denied();
            if (!TryProjectRow(raw, StudyFields, out var saved))
                return Malformed();
            return Result.WithSuccess(JsonSerializer.SerializeToElement(saved));
        }

        var rows = raw;
        if (kind == Operation.CourseRequests &&
            (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("items", out rows)))
            return Malformed();
        if (rows.ValueKind != JsonValueKind.Array)
            return Malformed();

        var fields = kind switch
        {
            Operation.CourseRequests => CourseFields,
            Operation.Subscriptions => SubscriptionFields,
            Operation.Payments => PaymentFields,
            _ => StudyFields
        };
        var owner = kind == Operation.CourseRequests ? "requesterId" : "employeeId";
        var items = new List<Dictionary<string, JsonElement>>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!Owned(row, owner, employeeId, scope)) return Denied();
            if (!TryProjectRow(row, fields, out var item)) return Malformed();
            items.Add(item);
        }

        if (kind != Operation.CourseRequests)
            return Result.WithSuccess(JsonSerializer.SerializeToElement(items));

        if (!ReadNumber(raw, "pageNumber", -1, out var pageNumber) || pageNumber < 1 ||
            !ReadNumber(raw, "pageSize", -1, out var pageSize) || pageSize < 1 ||
            !ReadNumber(raw, "totalCount", -1, out var totalCount) || totalCount < items.Count ||
            !ReadNumber(raw, "totalPages", -1, out var totalPages) || totalPages < 0)
            return Malformed();

        return Result.WithSuccess(JsonSerializer.SerializeToElement(new { items, pageNumber, pageSize, totalCount, totalPages }));
    }

    private static bool Owned(JsonElement row, string owner, Guid employeeId, MobileEffectiveContext scope)
    {
        if (row.ValueKind != JsonValueKind.Object ||
            !Guid.TryParse(Text(row, owner), out var recordEmployee) || recordEmployee != employeeId)
            return false;

        if (row.TryGetProperty("companyId", out var company) && company.ValueKind != JsonValueKind.Null &&
            (!Guid.TryParse(Text(row, "companyId"), out var actual) ||
             !Guid.TryParse(scope.EffectiveCompanyId, out var expected) || expected != actual))
            return false;

        return !row.TryGetProperty("tenantId", out var tenant) || tenant.ValueKind == JsonValueKind.Null ||
            string.Equals(Text(row, "tenantId"), scope.TenantId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryProjectRow(JsonElement row, string[] fields, out Dictionary<string, JsonElement> item)
    {
        item = new(StringComparer.Ordinal);
        if (!Guid.TryParse(Text(row, "id"), out var id) || id == Guid.Empty) return false;
        foreach (var field in fields)
        {
            if (!row.TryGetProperty(field, out var value)) continue;
            if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) return false;
            item[field] = value;
        }
        return true;
    }

    internal static Result<JsonElement> Invalid() => Result.WithFailure<JsonElement>(
        new Error("Learning.InvalidRequest", "Check the learning request fields."), code: "400");

    private static Result<JsonElement> Denied() => Result.WithFailure<JsonElement>(
        new Error("Learning.ScopeMismatch", "An active employee in this company is required."), code: "403");

    private static Result<JsonElement> Malformed() => Result.WithFailure<JsonElement>(
        new Error("Learning.InvalidResult", "The learning service did not confirm the requested data."), code: "502");
}
