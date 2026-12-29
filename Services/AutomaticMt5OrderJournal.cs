using System.Text.Json;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed record AutomaticMt5Order(
    Guid Id, DateTimeOffset CreatedAtUtc, TelegramChannelPost Source,
    string Symbol, string Side, decimal Volume, decimal StopLoss, decimal TakeProfit,
    string Status, long? Ticket, string Origin = "automatic", int TakeProfitIndex = 1, int TakeProfitCount = 1,
    string? Detail = null, decimal? EntryPrice = null, decimal? RiskAmount = null,
    decimal? RealizedPnl = null, DateTimeOffset? ClosedAtUtc = null);

public sealed class AutomaticMt5OrderJournal
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<AutomaticMt5OrderJournal> _logger;
    private List<AutomaticMt5Order> _orders = [];
    public event Action? Changed;

    public AutomaticMt5OrderJournal(IWebHostEnvironment environment, ILogger<AutomaticMt5OrderJournal> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "automatic-mt5-orders.json");
        _logger = logger;
        try
        {
            if (File.Exists(_path))
                _orders = JsonSerializer.Deserialize<List<AutomaticMt5Order>>(File.ReadAllText(_path)) ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not load automatic MT5 order history.");
        }
    }

    public IReadOnlyList<AutomaticMt5Order> Orders
    {
        get { lock (_gate) return _orders.OrderByDescending(order => order.CreatedAtUtc).ToArray(); }
    }

    public bool HasOrder(string sourceKey)
    {
        lock (_gate) return _orders.Any(order => order.Source.Key == sourceKey);
    }

    public bool CanRetry(string sourceKey)
    {
        lock (_gate)
        {
            var sourceOrders = _orders.Where(order => order.Source.Key == sourceKey).ToArray();
            return sourceOrders.Length > 0 && sourceOrders.All(IsRetryable);
        }
    }

    public AutomaticMt5Order? FindBySource(string sourceKey)
    {
        lock (_gate) return _orders.FirstOrDefault(order => order.Source.Key == sourceKey);
    }

    public IReadOnlyList<AutomaticMt5Order> FindAllBySource(string sourceKey)
    {
        lock (_gate) return _orders.Where(order => order.Source.Key == sourceKey)
            .OrderBy(order => order.TakeProfitIndex).ToArray();
    }

    public bool TryReserveGroup(IReadOnlyList<AutomaticMt5Order> orders, bool allowRetry = false)
    {
        if (orders.Count == 0 || orders.Any(order => order.Source.Key != orders[0].Source.Key))
            throw new ArgumentException("Orders must share one source.", nameof(orders));
        lock (_gate)
        {
            var sourceKey = orders[0].Source.Key;
            var previousOrders = _orders.Where(item => item.Source.Key == sourceKey).ToArray();
            if (previousOrders.Length > 0 && (!allowRetry || !previousOrders.All(IsRetryable))) return false;
            if (previousOrders.Length > 0)
                _orders.RemoveAll(item => item.Source.Key == sourceKey);
            _orders.AddRange(orders);
            if (!PersistLocked())
            {
                var ids = orders.Select(order => order.Id).ToHashSet();
                _orders.RemoveAll(order => ids.Contains(order.Id));
                _orders.AddRange(previousOrders);
                return false;
            }
        }
        Changed?.Invoke();
        return true;
    }

    public bool TryReserve(AutomaticMt5Order order)
    {
        lock (_gate)
        {
            if (_orders.Any(item => item.Source.Key == order.Source.Key)) return false;
            if (!SaveLocked(order)) return false;
        }
        Changed?.Invoke();
        return true;
    }

    public bool Save(AutomaticMt5Order order)
    {
        lock (_gate)
        {
            if (!SaveLocked(order)) return false;
        }
        Changed?.Invoke();
        return true;
    }

    private bool SaveLocked(AutomaticMt5Order order)
    {
        var previous = _orders.FirstOrDefault(item => item.Id == order.Id);
        _orders.RemoveAll(item => item.Id == order.Id);
        _orders.Add(order);
        if (PersistLocked()) return true;
        _orders.RemoveAll(item => item.Id == order.Id);
        if (previous is not null) _orders.Add(previous);
        return false;
    }

    private static bool IsRetryable(AutomaticMt5Order order) =>
        order.Ticket is null && (order.Status is "rejected" or "not_sent");

    private bool PersistLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_orders));
            File.Move(_path + ".tmp", _path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Could not persist automatic MT5 order history.");
            return false;
        }
    }
}
