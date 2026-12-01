using TradeFlow.Application.Customers.Contracts;
using TradeFlow.Domain.Customers;

namespace TradeFlow.Application.Customers.Services;

public sealed class CustomersModule : ICustomersModule
{
    private readonly ICustomerAccountRepository _repository;

    public CustomersModule(ICustomerAccountRepository repository)
    {
        _repository = repository;
    }

    public async Task<IReadOnlyList<CustomerContractKnowledgeSnapshot>> ListActiveContractSnapshotsAsync(
        CancellationToken cancellationToken = default)
    {
        var accounts = await _repository.ListAllAsync(cancellationToken);
        var snapshots = new List<CustomerContractKnowledgeSnapshot>();

        foreach (var account in accounts.Where(a => a.IsActive))
        {
            foreach (var contract in account.Contracts.Where(c => c.IsActive))
            {
                snapshots.Add(new CustomerContractKnowledgeSnapshot(
                    account.Id.Value,
                    account.CompanyName,
                    account.TaxId,
                    account.Tier.ToString(),
                    account.CreditLimit,
                    account.Currency,
                    account.PaymentTermsDays,
                    contract.ContractNumber,
                    contract.Title,
                    contract.TermsText,
                    contract.DiscountPercent,
                    contract.EffectiveFrom,
                    contract.ExpiresAt));
            }
        }

        return snapshots;
    }

    public async Task<CustomerRiskProfileSnapshot?> GetCustomerRiskProfileAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        var account = await _repository.GetByIdAsync(new CustomerAccountId(customerId), cancellationToken);
        if (account is null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var activeContracts = account.Contracts
            .Where(c => c.IsActive && c.ExpiresAt >= now)
            .ToList();

        return new CustomerRiskProfileSnapshot(
            account.Id.Value,
            account.CompanyName,
            account.Tier.ToString(),
            account.CreditLimit,
            account.Currency,
            account.PaymentTermsDays,
            account.IsActive,
            activeContracts.Count,
            activeContracts.Count > 0 ? activeContracts.Max(c => c.DiscountPercent) : 0m);
    }
}
