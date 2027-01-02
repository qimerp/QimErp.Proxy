namespace QimErp.Proxy.Mobile.Shared.Contracts;

public sealed record MobileCelebration(
    string Id, string Name, string? AvatarUrl, string Type, string Date, string Label, int? YearsCount, int DaysUntil);

public sealed record MobileOutEmployee(
    string Id, string Name, string? ProfilePicture, string? JobTitle, string? OrganizationalUnit,
    string? BackOn, bool IsPartialDay);

public sealed record MobileOutPage(List<MobileOutEmployee> Items, int TotalCount, int Page, int PageSize);
