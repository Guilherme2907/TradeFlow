using Microsoft.EntityFrameworkCore;
using TradeFlow.Domain.Common;
using TradeFlow.Domain.Inventory;

namespace TradeFlow.Infrastructure.Modules.Inventory.Persistence;

public class InventoryRepository : IInventoryRepository
{
    private readonly InventoryDbContext _context;

    public InventoryRepository(InventoryDbContext context)
    {
        _context = context;
    }

    public async Task<InventoryItem?> GetByProductIdAsync(ProductId productId, CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .FirstOrDefaultAsync(x => x.ProductId == productId, cancellationToken);
    }

    public async Task<IReadOnlyList<InventoryItem>> GetByProductIdsAsync(
        IReadOnlyCollection<ProductId> productIds,
        CancellationToken cancellationToken = default)
    {
        if (productIds.Count == 0)
        {
            return [];
        }

        var distinctIds = productIds.Distinct().ToList();
        return await _context.InventoryItems
            .AsNoTracking()
            .Where(x => distinctIds.Contains(x.ProductId))
            .ToListAsync(cancellationToken);
    }

    public async Task<InventoryItem?> GetByProductIdForUpdateAsync(ProductId productId, CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .FromSqlInterpolated($"SELECT *, xmin FROM inventory.inventory_items WHERE product_id = {productId.Value} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<InventoryItem>> GetByProductIdsForUpdateAsync(
        IReadOnlyCollection<ProductId> productIds,
        CancellationToken cancellationToken = default)
    {
        if (productIds.Count == 0)
            return [];

        var sortedGuids = productIds
            .Select(p => p.Value)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        return await _context.InventoryItems
            .FromSqlInterpolated($"SELECT *, xmin FROM inventory.inventory_items WHERE product_id = ANY({sortedGuids}) ORDER BY product_id FOR UPDATE")
            .ToListAsync(cancellationToken);
    }

    public async Task<InventoryItem?> GetBySkuAsync(string sku, CancellationToken cancellationToken = default)
    {
        var normalizedSku = sku.Trim().ToUpperInvariant();
        return await _context.InventoryItems
            .FirstOrDefaultAsync(x => x.Sku == normalizedSku, cancellationToken);
    }

    public async Task<IReadOnlyList<InventoryItem>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .AsNoTracking()
            .OrderBy(x => x.Sku)
            .ToListAsync(cancellationToken);
    }

    public async Task AddAsync(InventoryItem item, CancellationToken cancellationToken = default)
    {
        await _context.InventoryItems.AddAsync(item, cancellationToken);
    }

    public void Update(InventoryItem item)
    {
        _context.InventoryItems.Update(item);
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return _context.SaveChangesAsync(cancellationToken);
    }
}
