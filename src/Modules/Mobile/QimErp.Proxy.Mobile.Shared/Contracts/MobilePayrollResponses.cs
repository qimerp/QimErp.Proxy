namespace QimErp.Proxy.Mobile.Shared.Contracts;

public sealed record MobileTravelAuthorization(
    Guid Id, string AuthorizationNumber, string Status, string Destination,
    DateOnly DepartureDate, DateOnly ReturnDate, string CurrencyCode);

public sealed record MobileLoan(
    Guid Id, string LoanCode, decimal PrincipalAmount, decimal InterestRate, int TotalInstallments,
    int RemainingInstallments, decimal RemainingBalance, decimal MonthlyPayment,
    string LoanDate, string? FirstPaymentDate, string Status, string? Purpose);

public sealed record MobileAdvance(
    Guid Id, string Code, decimal Amount, string RequestDate, string? ApprovalDate, string? PaymentDate,
    string Status, string Type, decimal? ApprovedAmount, int RepaymentMonths, decimal MonthlyDeduction);
