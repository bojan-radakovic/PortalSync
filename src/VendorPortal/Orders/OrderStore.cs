using VendorPortal.Chaos;

namespace VendorPortal.Orders;

public enum OrderStatus
{
    New,
    Processing,
    Shipped,
    Cancelled
}

public sealed record Order(string Number, OrderStatus Status);

/// <summary>Orders kept in memory. One lock guards everything, so each save is atomic.</summary>
public sealed class OrderStore
{
    private sealed class Entry(Order order)
    {
        public Order Order = order;
        public int Attempts;
        public int StoredSaves;
        public readonly HashSet<string> ConfirmationIds = [];
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = Enumerable.Range(1, 200)
        .Select(i => new Order($"ORD-{i:D4}", (OrderStatus)((i - 1) % 4)))
        .ToDictionary(o => o.Number, o => new Entry(o), StringComparer.OrdinalIgnoreCase);

    public Order? Find(string number)
    {
        lock (_lock)
        {
            return _entries.GetValueOrDefault(number)?.Order;
        }
    }

    /// <summary>
    /// Saves a status. Returns the confirmation id, or null when chaos made the save fail.
    /// With <see cref="FailureMode.AfterSave"/> the change is stored even though it "failed".
    /// </summary>
    public string? Save(string number, OrderStatus status, ChaosSettings chaos)
    {
        lock (_lock)
        {
            var entry = _entries[number];
            entry.Attempts++;

            var fails = entry.Attempts <= chaos.FailFirstSaves
                || Random.Shared.NextDouble() < chaos.FailureRate;

            if (fails && chaos.FailureMode == FailureMode.BeforeSave)
            {
                return null;
            }

            var confirmationId = $"CNF-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
            entry.Order = entry.Order with { Status = status };
            entry.ConfirmationIds.Add(confirmationId);
            entry.StoredSaves++;

            return fails ? null : confirmationId;
        }
    }

    /// <summary>Every id ever issued stays valid, so a later save cannot hide an earlier one.</summary>
    public bool HasConfirmation(string number, string confirmationId)
    {
        lock (_lock)
        {
            return _entries.GetValueOrDefault(number)?.ConfirmationIds.Contains(confirmationId) ?? false;
        }
    }

    public IReadOnlyDictionary<string, int> StoredSaves()
    {
        lock (_lock)
        {
            return _entries.Values
                .Where(e => e.StoredSaves > 0)
                .ToDictionary(e => e.Order.Number, e => e.StoredSaves);
        }
    }

    public void ResetCounters()
    {
        lock (_lock)
        {
            foreach (var entry in _entries.Values)
            {
                entry.Attempts = 0;
                entry.StoredSaves = 0;
            }
        }
    }
}
