namespace TradeFlow.Application.Customers.Contracts;

public sealed record CustomerContractKnowledgeSnapshot(
    Guid CustomerId,
    string CompanyName,
    string TaxId,
    string Tier,
    decimal CreditLimit,
    string Currency,
    int PaymentTermsDays,
    string ContractNumber,
    string ContractTitle,
    string TermsText,
    decimal DiscountPercent,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset ExpiresAt);

public sealed record CustomerRiskProfileSnapshot(
    Guid CustomerId,
    string CompanyName,
    string Tier,
    decimal CreditLimit,
    string Currency,
    int PaymentTermsDays,
    bool IsActive,
    int ActiveContractsCount,
    decimal MaxActiveDiscountPercent);

/// <summary>
/// Explicit in-process public contract exposed by the Customers bounded context (ADR-0007 / ADR-0021).
/// Allows authorized internal services (such as the AI RAG ingestion pipeline and Risk Workflow) to read customer snapshots
/// without coupling to Customers domain entities or persistence tables.
/// </summary>
public interface ICustomersModule
{
    Task<IReadOnlyList<CustomerContractKnowledgeSnapshot>> ListActiveContractSnapshotsAsync(
        CancellationToken cancellationToken = default);

    Task<CustomerRiskProfileSnapshot?> GetCustomerRiskProfileAsync(
        Guid customerId,
        CancellationToken cancellationToken = default);
}
