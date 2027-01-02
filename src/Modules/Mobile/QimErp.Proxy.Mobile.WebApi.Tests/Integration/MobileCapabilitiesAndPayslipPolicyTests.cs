using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Constants;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public class MobileCapabilitiesAndPayslipPolicyTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly string CompanyA = "11111111-1111-4111-8111-111111111111";
    private static readonly string CompanyB = "22222222-2222-4222-8222-222222222222";

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Refresh_preserves_platform_status_and_forbids_storage(HttpStatusCode expected)
    {
        using var client = CreateClient((req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Post);
            req.RequestUri!.PathAndQuery.Should().Be("/api/auth/token/refresh");
            req.Headers.Authorization.Should().BeNull();
            return new HttpResponseMessage(expected)
            {
                Content = new StringContent("""{"isSuccess":false,"error":{"code":"Auth.Test","message":"Failure"}}""",
                    Encoding.UTF8, "application/json")
            };
        });
        using var body = new StringContent("""{"accessToken":"expired-fixture","refreshToken":"fixture-refresh"}""",
            Encoding.UTF8, "application/json");
        using var result = await client.PostAsync(MobileApiConstants.Url.AuthRefresh, body);
        result.StatusCode.Should().Be(expected);
        AssertStrictNoStore(result);
        var response = await result.Content.ReadAsStringAsync();
        response.Should().NotContain("fixture-refresh").And.NotContain("expired-fixture");
    }

    [Fact]
    public async Task Capabilities_matrix_rechecks_company_context_and_exposes_explicit_channel_statuses()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));

        var unauth = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            tenantId: "tenant-cap",
            companyScope: "list",
            companyIds: CompanyA,
            defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);

        var denied = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var ok = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        ok.Headers.CacheControl?.NoStore.Should().BeTrue();

        using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("channel").GetString().Should().Be("mobile");
        data.GetProperty("proxyBoundary").GetString().Should().Be("proxy-only");
        data.GetProperty("tenantId").GetString().Should().Be("tenant-cap");
        data.GetProperty("companyId").GetString().Should().Be(CompanyA);

        var caps = data.GetProperty("capabilities").EnumerateArray().ToList();
        foreach (var kind in new[] { "concerns", "incidents" })
            caps.Should().Contain(c => c.GetProperty("key").GetString() == "speakup." + kind && c.GetProperty("status").GetString() == "Supported");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "speakup.anonymous" && c.GetProperty("status").GetString() == "Web-only");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.return" && c.GetProperty("status").GetString() == "Supported");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "payslips.read" && c.GetProperty("status").GetString() == "Read-only");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.delegations" && c.GetProperty("status").GetString() == "Web-only");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.bulk-approve" && c.GetProperty("status").GetString() == "Unsupported");
    }

    [Theory]
    [InlineData("/api/mobile/celebrations", "/api/hr/dashboard/celebrations?currentWeek=true")]
    [InlineData("/api/mobile/celebrations?currentWeek=false&afterId=11111111-1111-4111-8111-111111111111%3Abirthday",
        "/api/hr/dashboard/celebrations?currentWeek=true&afterId=11111111-1111-4111-8111-111111111111%3Abirthday")]
    [InlineData("/api/mobile/timeoff/whos-out?scope=company&period=upcoming&category=sick&page=2&pageSize=10",
        "/api/hr/dashboard/who-is-out/page?scope=team&period=today&category=all&page=2&pageSize=10")]
    public async Task Dashboard_reads_fix_the_scope_forward_the_caller_and_minimise_personal_data(string path, string expected)
    {
        var calls = 0;
        var celebrations = expected.Contains("celebrations", StringComparison.Ordinal);
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be(expected);
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            request.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            return JsonOk(celebrations
                ? """{"isSuccess":true,"data":[{"id":"a:anniversary","type":"ANNIVERSARY","yearsCount":3,"daysUntil":-1,"name":"Lee","email":"private"}]}"""
                : """{"isSuccess":true,"data":{"items":[{"id":"a","name":"Lee","backOn":"Monday","email":"private","leaveType":"private","category":"private"}],"totalCount":12,"page":2,"pageSize":10,"scopeCounts":{"company":58}}}""");
        });

        using var anonymous = await client.GetAsync(path);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);
        using var allowed = await client.GetAsync(path);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(allowed);
        var payload = await allowed.Content.ReadAsStringAsync();
        payload.Should().NotContain("private").And.NotContain("scopeCounts");
        using var doc = JsonDocument.Parse(payload);
        var data = doc.RootElement.GetProperty("data");
        if (celebrations)
        {
            data[0].GetProperty("yearsCount").GetInt32().Should().Be(3);
            data[0].GetProperty("daysUntil").GetInt32().Should().Be(-1);
        }
        else
        {
            data.GetProperty("items")[0].GetProperty("backOn").GetString().Should().Be("Monday");
            data.GetProperty("totalCount").GetInt32().Should().Be(12);
        }
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Linked_claim_rechecks_approved_trip_and_scope_before_a_single_write()
    {
        var reads = 0;
        var writes = 0;
        using var client = CreateClient((request, _) =>
        {
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            if (request.Method == HttpMethod.Get)
            {
                reads++;
                return JsonOk("""
                    {"isSuccess":true,"data":[{"id":"c6b1eb38-d99a-4a89-aaf2-ea702b65a39a","status":"Approved",
                    "authorizationNumber":"TR-22","destination":"Kumasi","currencyCode":"GHS"}]}
                    """);
            }
            writes++;
            return JsonOk("""{"isSuccess":true,"data":{"id":"claim"}}""");
        });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        Task<HttpResponseMessage> Submit(string code) => client.PostAsync(MobileApiConstants.Url.PayrollClaimsRequest,
            new StringContent($$"""
                {"requestedAmount":150,"category":"Travel","travelAuthorizationId":"c6b1eb38-d99a-4a89-aaf2-ea702b65a39a","travelAuthorizationCode":"{{code}}"}
                """, Encoding.UTF8, "application/json"));
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        using var denied = await Submit("TR-22");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        reads.Should().Be(0);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);
        using var stale = await Submit("TR-23");
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        writes.Should().Be(0);
        using var valid = await Submit("TR-22");
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(valid);
        reads.Should().Be(2);
        writes.Should().Be(1);
    }

    [Fact]
    public async Task Trip_picker_uses_the_callers_approved_trips_and_excludes_private_payment_fields()
    {
        var calls = 0;
        const string path = "/api/mobile/payroll/travel-authorizations?employeeId=other&status=Draft";
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be("/api/payroll/dashboard/my-travel-authorizations?status=Approved");
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            return JsonOk("""
                {"isSuccess":true,"data":[{"id":"c6b1eb38-d99a-4a89-aaf2-ea702b65a39a","status":"Approved",
                "authorizationNumber":"TR-22","destination":"Kumasi","departureDate":"2027-01-10","returnDate":"2027-01-13",
                "currencyCode":"GHS","employeeEmail":"private","estimatedTotal":123,"purpose":"private"}]}
                """);
        });
        using var anonymous = await client.GetAsync(path);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);
        using var allowed = await client.GetAsync(path);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(allowed);
        var json = await allowed.Content.ReadAsStringAsync();
        json.Should().Contain("TR-22").And.Contain("2027-01-13").And.NotContain("private").And.NotContain("estimatedTotal");
        calls.Should().Be(1);
    }

    [Theory]
    [InlineData("/api/mobile/loans", "/api/payroll/dashboard/my-loans", "remainingBalance")]
    [InlineData("/api/mobile/advances", "/api/payroll/dashboard/my-advances", "monthlyDeduction")]
    public async Task Payroll_reads_restrict_scope_and_project_only_mobile_fields(string path, string expected, string amount)
    {
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be(expected);
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            return JsonOk("""
                {"isSuccess":true,"data":[{"id":"c6b1eb38-d99a-4a89-aaf2-ea702b65a39a","status":"Active",
                  "remainingBalance":120.75,"monthlyDeduction":120.75,"employeeEmail":"private",
                  "disbursementAccountNumber":"private","notes":"private","approvedByName":"private"}]}
                """);
        });
        using var anonymous = await client.GetAsync(path);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);
        using var allowed = await client.GetAsync(path + "?employeeId=other");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(allowed);
        var payload = await allowed.Content.ReadAsStringAsync();
        payload.Should().NotContain("private");
        using var doc = JsonDocument.Parse(payload);
        doc.RootElement.GetProperty("data")[0].GetProperty(amount).GetDecimal().Should().Be(120.75m);
        calls.Should().Be(1);
    }

    [Theory]
    [InlineData("/api/mobile/loans")]
    [InlineData("/api/mobile/advances")]
    [InlineData("/api/mobile/payroll/travel-authorizations")]
    [InlineData("/api/mobile/payroll/claims")]
    public async Task Payroll_reads_preserve_module_denials_and_connection_failures(string path)
    {
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/hr/employees/me")
                return JsonOk("""{"isSuccess":true,"data":{"id":"3e741f78-f2cf-4b89-bc94-e24eb0bc8681"}}""");

            if (++calls == 2)
                throw new HttpRequestException("Unavailable");

            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"isSuccess":false,"message":"Forbidden"}""", Encoding.UTF8, "application/json")
            };
        });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            tenantId: "tenant-payroll", companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var unavailable = await client.GetAsync(path);
        unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        AssertStrictNoStore(unavailable);
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData("/api/mobile/performance/goals", "GET")]
    [InlineData("/api/mobile/performance/reviews/page", "POST")]
    public async Task Performance_reads_reject_wrong_company_and_report_unavailable_services(string path, string method)
    {
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == "/api/hr/employees/me")
                return JsonOk("""{"isSuccess":true,"data":{"id":"3e741f78-f2cf-4b89-bc94-e24eb0bc8681"}}""");

            throw new HttpRequestException("Unavailable");
        });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            tenantId: "tenant-performance", companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        Task<HttpResponseMessage> SendAsync() => method == "GET"
            ? client.GetAsync(path)
            : client.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));

        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        using var denied = await SendAsync();
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);
        using var unavailable = await SendAsync();
        unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        AssertStrictNoStore(unavailable);
    }

    [Fact]
    public async Task Payslip_endpoints_carry_strict_no_store_headers_and_enforce_company_isolation()
    {
        var payslipId = Guid.NewGuid();
        var downstreamCalls = 0;

        using var client = CreateClient((request, _) =>
        {
            Interlocked.Increment(ref downstreamCalls);
            if (request.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
            {
                var pdf = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("%PDF-1.4\n"u8.ToArray())
                };
                pdf.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                pdf.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "payslip.pdf"
                };
                return pdf;
            }

            return JsonOk("""{"isSuccess":true,"data":{"id":"p1","netPay":2500}}""");
        });

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list",
            companyIds: CompanyA,
            defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var page = await client.PostAsync(MobileApiConstants.Url.PayslipsPage, new StringContent("""{"pageNumber":1,"pageSize":10}""", Encoding.UTF8, "application/json"));
        var detail = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}");
        var download = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}/download");
        var ack = await client.PostAsync($"/api/mobile/payslips/{payslipId:D}/acknowledge", null);
        var comp = await client.GetAsync(MobileApiConstants.Url.Compensation);

        foreach (var response in new[] { page, detail, download, ack, comp })
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertStrictNoStore(response);
        }

        downstreamCalls.Should().Be(5);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        var deniedPayslip = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}");
        deniedPayslip.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        downstreamCalls.Should().Be(5);
    }

    [Theory]
    [InlineData("GET", "/api/mobile/approvals/pending")]
    [InlineData("GET", "/api/mobile/approvals/summary")]
    [InlineData("POST", "/api/mobile/approvals/return")]
    [InlineData("GET", "/api/mobile/capabilities")]
    [InlineData("GET", "/api/mobile/payslips/11111111-1111-4111-8111-111111111111")]
    public async Task Unauthenticated_mobile_proxy_calls_return_401(string method, string path)
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("POST", "/api/mobile/approvals/bulk-approve")]
    [InlineData("GET", "/api/mobile/hr/admin/demo")]
    public async Task Unsupported_admin_or_web_only_routes_return_404(string method, string path)
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage LearningOk(object data) =>
        JsonOk(JsonSerializer.Serialize(new { isSuccess = true, data }));

    private static StringContent LearningBody(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static void LearningCaller(HttpClient client, string company)
    {
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            tenantId: "tenant-lesson-fixtures", companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", company);
    }

    [Fact]
    public async Task Learning_catalog_requires_company_access_and_redacts_nested_authoring_content()
    {
        var course = Guid.NewGuid();
        var path = $"/api/mobile/learning/catalog/courses/{course}";
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be($"/api/hr/learning/catalog/courses/{course}");
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            return LearningOk(new
            {
                id = course, title = "Course", instructorEmail = "private", thumbnail = "private",
                modules = new[] { new
                {
                    title = "Intro", lessons = new[] { new
                    {
                        title = "Lesson", isUnlocked = false, url = "private", bodyMarkdown = "private",
                        quizzes = new[] { new { title = "Review", questionCount = 3, correctAnswer = "private" } }
                    } }
                } }
            });
        });

        using var anonymous = await client.GetAsync(path);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        LearningCaller(client, CompanyB);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);

        LearningCaller(client, CompanyA);
        using var allowed = await client.GetAsync(path);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(allowed);
        var payload = await allowed.Content.ReadAsStringAsync();
        payload.Should().NotContain("private");
        using var json = JsonDocument.Parse(payload);
        var lesson = json.RootElement.GetProperty("data").GetProperty("modules")[0].GetProperty("lessons")[0];
        lesson.GetProperty("isUnlocked").GetBoolean().Should().BeFalse();
        lesson.GetProperty("quizzes")[0].GetProperty("questionCount").GetInt32().Should().Be(3);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Learning_lesson_rechecks_enrollment_and_unlock_before_returning_notes()
    {
        var courseId = Guid.NewGuid();
        var enrollmentId = Guid.NewGuid();
        var lessonId = Guid.NewGuid();
        var path = $"/api/mobile/learning/enrollments/{enrollmentId}/lessons";
        var unlocked = false;
        var lists = 0;
        var details = 0;
        using var client = CreateClient((request, _) =>
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            var url = request.RequestUri!.PathAndQuery;
            if (url == "/api/hr/learning/catalog/my-learning")
                return LearningOk(new[] { new { courseId, enrollmentId, status = "inProgress" } });
            var row = new { id = lessonId, courseId, isUnlocked = unlocked, title = "Introduction",
                bodyMarkdown = "Lesson notes", transcriptText = "Transcript", blobStoragePath = "private", metadata = "private" };
            if (url == $"/api/hr/learning/courses/{courseId}/lessons")
            {
                lists++;
                return LearningOk(new[] { row });
            }
            url.Should().Be($"/api/hr/learning/lessons/{lessonId}");
            details++;
            return LearningOk(row);
        });
        LearningCaller(client, CompanyA);
        using var other = await client.GetAsync($"/api/mobile/learning/enrollments/{Guid.NewGuid()}/lessons");
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
        lists.Should().Be(0);
        using var list = await client.GetAsync(path);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(list);
        (await list.Content.ReadAsStringAsync()).Should().Contain("Introduction")
            .And.NotContain("Lesson notes").And.NotContain("Transcript").And.NotContain("private");
        using var blocked = await client.GetAsync($"{path}/{lessonId}");
        blocked.StatusCode.Should().Be(HttpStatusCode.NotFound);
        details.Should().Be(0);
        unlocked = true;
        using var detail = await client.GetAsync($"{path}/{lessonId}");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(detail);
        (await detail.Content.ReadAsStringAsync()).Should().Contain("Lesson notes")
            .And.Contain("Transcript").And.NotContain("private");
        details.Should().Be(1);
    }

    [Fact]
    public async Task Learning_quiz_exposes_only_the_assigned_snapshot_and_grades_only_the_callers_attempt()
    {
        var courseId = Guid.NewGuid();
        var enrollmentId = Guid.NewGuid();
        var lessonId = Guid.NewGuid();
        var quizId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var questionId = Guid.NewGuid();
        var optionId = Guid.NewGuid();
        var path = $"/api/mobile/learning/enrollments/{enrollmentId}/lessons/{lessonId}/quiz";
        var starts = 0;
        var submits = 0;
        var lesson = new { id = lessonId, courseId, isUnlocked = true, lessonType = "quiz", quizId };
        var attempt = new
        {
            id = attemptId, enrollmentId, quizId, status = "inProgress", attemptNumber = 1,
            questions = new[] { new
            {
                id = questionId, quizId, questionText = "Assigned question", questionType = "TrueFalse",
                correctAnswer = "private", options = new[]
                {
                    new { id = optionId, text = "True", isCorrect = true },
                    new { id = Guid.NewGuid(), text = "False", isCorrect = false }
                }
            } }
        };
        using var client = CreateClient((request, _) =>
        {
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            var url = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Post)
            {
                if (url == $"/api/hr/learning/quizzes/{quizId}/attempts")
                {
                    using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    body.RootElement.GetProperty("enrollmentId").GetGuid().Should().Be(enrollmentId);
                    body.RootElement.GetProperty("expectedAttemptNumber").GetInt32().Should().Be(1);
                    starts++;
                    return LearningOk(attempt);
                }
                url.Should().Be($"/api/hr/learning/quizzes/attempts/{attemptId}/submit");
                using var submitted = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var answer = submitted.RootElement.GetProperty("answers")[0];
                answer.GetProperty("questionId").GetGuid().Should().Be(questionId);
                answer.GetProperty("selectedOptionIds")[0].GetGuid().Should().Be(optionId);
                submits++;
                return LearningOk(new { id = attemptId, enrollmentId, quizId, status = "graded", attemptNumber = 1,
                    passed = true, score = 100, answers = new[] { "private" } });
            }
            if (url == "/api/hr/learning/catalog/my-learning")
                return LearningOk(new[] { new { courseId, enrollmentId, status = "inProgress" } });
            if (url == $"/api/hr/learning/courses/{courseId}/lessons") return LearningOk(new[] { lesson });
            if (url == $"/api/hr/learning/lessons/{lessonId}") return LearningOk(lesson);
            if (url == $"/api/hr/learning/quizzes/{quizId}")
                return LearningOk(new { id = quizId, lessonId, courseId, isBankTemplate = false, isPersonalized = true,
                    questionCount = 1, questions = new[] { new { questionText = "private" } } });
            url.Should().Be($"/api/hr/learning/quizzes/{quizId}/attempts?enrollmentId={enrollmentId}");
            return starts == 0 ? LearningOk(Array.Empty<object>()) : LearningOk(new[] { attempt });
        });
        LearningCaller(client, CompanyA);
        using var preview = await client.GetAsync(path);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        (await preview.Content.ReadAsStringAsync()).Should().NotContain("private");
        starts.Should().Be(0);
        using var start = await client.PostAsync(path + "/attempts", LearningBody(new { expectedAttemptNumber = 1 }));
        start.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(start);
        (await start.Content.ReadAsStringAsync()).Should().Contain("Assigned question")
            .And.NotContain("private").And.NotContain("isCorrect").And.NotContain("correctAnswer");
        starts.Should().Be(1);
        Task<HttpResponseMessage> Submit(Guid id, Guid option) => client.PostAsync($"{path}/attempts/{id}/submit",
            LearningBody(new { answers = new[] { new { questionId, selectedOptionIds = new[] { option } } } }));
        using var foreign = await Submit(Guid.NewGuid(), optionId);
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var invalid = await Submit(attemptId, Guid.NewGuid());
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        submits.Should().Be(0);
        using var grade = await Submit(attemptId, optionId);
        grade.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(grade);
        (await grade.Content.ReadAsStringAsync()).Should().Contain("Graded").And.Contain("100").And.NotContain("private");
        submits.Should().Be(1);
    }

    [Fact]
    public async Task Learning_funding_binds_the_employee_and_rejects_foreign_records_and_owner_overrides()
    {
        const string path = "/api/mobile/learning/sponsored-studies";
        var employeeId = Guid.NewGuid();
        var writes = 0;
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            var url = request.RequestUri!.PathAndQuery;
            if (url == "/api/hr/employees/me") return LearningOk(new { id = employeeId });
            if (url == "/api/hr/learning/sponsored-studies/my")
                return LearningOk(new[] { new { id = Guid.NewGuid(), employeeId = Guid.NewGuid(), institution = "private" } });
            request.Method.Should().Be(HttpMethod.Post);
            url.Should().Be("/api/hr/learning/sponsored-studies");
            using var studyBody = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            studyBody.RootElement.GetProperty("employeeId").GetGuid().Should().Be(employeeId);
            writes++;
            return LearningOk(new { id = Guid.NewGuid(), employeeId, companyId = CompanyA,
                programmeName = "Sample course", status = "Pending", paymentAccount = "private" });
        });
        var study = new Dictionary<string, object>
        {
            ["programmeName"] = "Sample course", ["institution"] = "Sample school", ["sponsoredAmount"] = 100,
            ["currencyCode"] = "GHS", ["bondMonths"] = 3, ["startDate"] = "2030-01-05"
        };
        LearningCaller(client, CompanyB);
        using var denied = await client.PostAsync(path, LearningBody(study));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);
        LearningCaller(client, CompanyA);
        using var other = await client.GetAsync(path + "/my");
        other.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await other.Content.ReadAsStringAsync()).Should().NotContain("private");
        using var forged = await client.PostAsync(path,
            LearningBody(new Dictionary<string, object>(study) { ["employeeId"] = Guid.NewGuid() }));
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        writes.Should().Be(0);
        using var saved = await client.PostAsync(path, LearningBody(study));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(saved);
        (await saved.Content.ReadAsStringAsync()).Should().Contain("Sample course")
            .And.NotContain("employeeId").And.NotContain("private");
        writes.Should().Be(1);
    }

    [Fact]
    public async Task Public_cv_restricts_scope_and_returns_only_section_visibility()
    {
        const string path = "/api/mobile/profile/public-cv";
        var calls = 0;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be("/api/hr/public-profiles/me");
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            return LearningOk(new
            {
                exists = true, policyEnabled = true, status = "Published", hasUnpublishedChanges = calls > 1,
                biography = "private", headline = "private", slug = "private", consentNoticeText = "private",
                sections = new[]
                {
                    new { sectionKey = "Qualifications", ceiling = "Optional", isIncluded = true,
                        effectivelyVisible = true, itemIds = new[] { "private" } },
                    new { sectionKey = "private", ceiling = "Required", isIncluded = true,
                        effectivelyVisible = true, itemIds = new[] { "private" } }
                }
            });
        });
        LearningCaller(client, CompanyB);
        using var denied = await client.GetAsync(path);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        LearningCaller(client, CompanyA);
        using var forged = await client.GetAsync(path + "?employeeId=other");
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        calls.Should().Be(0);
        foreach (var expected in new[] { true, false })
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertStrictNoStore(response);
            var text = await response.Content.ReadAsStringAsync();
            text.Should().NotContain("private");
            using var doc = JsonDocument.Parse(text);
            var sections = doc.RootElement.GetProperty("data").GetProperty("sections");
            sections.GetArrayLength().Should().Be(1);
            sections[0].GetProperty("visible").GetBoolean().Should().Be(expected);
        }
    }

    [Fact]
    public async Task Learning_skills_resolve_the_caller_filter_the_catalog_and_reject_owner_or_source_overrides()
    {
        const string root = "/api/mobile/learning/skills";
        var owner = Guid.NewGuid();
        var skillId = Guid.NewGuid();
        var writes = 0;
        var calls = 0;
        var wrongOwner = true;
        using var client = CreateClient((request, _) =>
        {
            calls++;
            var path = request.RequestUri!.PathAndQuery;
            request.Headers.GetValues("X-Company-Id").Should().Equal(CompanyA);
            if (path == "/api/hr/employees/me") return LearningOk(new { id = owner });
            if (path == "/api/hr/learning/skills/page")
            {
                using var search = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                search.RootElement.GetProperty("searchTerm").GetString().Should().Be("Data");
                return LearningOk(new { pageNumber = 1, pageSize = 25, totalCount = 1, totalPages = 1,
                    items = new[] { new { id = skillId, name = "Data analysis", employeeName = "private" } } });
            }
            path.Should().Be($"/api/hr/learning/employees/{owner}/skills");
            var skill = new { id = Guid.NewGuid(), skillId, employeeId = wrongOwner ? Guid.NewGuid() : owner,
                employeeName = "private", employeeCode = "private", skillName = "Data analysis", currentProficiency = "Advanced" };
            if (request.Method == HttpMethod.Get) return LearningOk(new[] { skill });
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            body.RootElement.GetProperty("source").GetString().Should().Be("manual");
            body.RootElement.GetProperty("skillId").GetGuid().Should().Be(skillId);
            body.RootElement.TryGetProperty("employeeId", out var ignored).Should().BeFalse();
            writes++;
            return LearningOk(skill);
        });
        void SetCompany(string id)
        {
            client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
                tenantId: "tenant-skill-fixture", companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
            client.DefaultRequestHeaders.Remove("X-Company-Id");
            client.DefaultRequestHeaders.Add("X-Company-Id", id);
        }
        SetCompany(CompanyB);
        using var denied = await client.GetAsync(root + "/my");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        calls.Should().Be(0);
        SetCompany(CompanyA);
        using var foreign = await client.GetAsync(root + "/my");
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrongOwner = false;
        using var page = await client.PostAsync(root + "/page", LearningBody(new { page = 1, pageSize = 25, search = "Data" }));
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(page);
        (await page.Content.ReadAsStringAsync()).Should().Contain("Data analysis").And.NotContain("private");
        using var forged = await client.PostAsync(root + "/my",
            LearningBody(new { skillId, currentProficiency = "advanced", employeeId = Guid.NewGuid(), source = "course" }));
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        writes.Should().Be(0);
        using var added = await client.PostAsync(root + "/my", LearningBody(new { skillId, currentProficiency = "advanced" }));
        added.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStrictNoStore(added);
        (await added.Content.ReadAsStringAsync()).Should().Contain("advanced").And.NotContain("private").And.NotContain("employeeId");
        writes.Should().Be(1);
    }

    private static void AssertStrictNoStore(HttpResponseMessage response)
    {
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.NoCache.Should().BeTrue();
        response.Headers.CacheControl.Private.Should().BeTrue();
        response.Headers.Pragma.ToString().Should().Contain("no-cache");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(_ => new StubHttpClientFactory(handler));
            });
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelegateHandler(handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(handler(request, ct));
    }
}
