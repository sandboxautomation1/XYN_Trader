using System.Text.Json;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed record AutomaticMt5Order(
    Guid Id, DateTimeOffset CreatedAtUtc, TelegramChannelPost Source,
    string Symbol, string Side, decimal Volume, decimal StopLoss, decimal TakeProfit,
    string Status, long? Ticket, string Origin = "automatic", int TakeProfitIndex = 1, int TakeProfitCount = 1,
    string? Detail = null);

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

    public AutomaticMt5Order? FindBySource(string sourceKey)
    {
        lock (_gate) return _orders.FirstOrDefault(order => order.Source.Key == sourceKey);
    }

    public IReadOnlyList<AutomaticMt5Order> FindAllBySource(string sourceKey)
    {
        lock (_gate) return _orders.Where(order => order.Source.Key == sourceKey)
            .OrderBy(order => order.TakeProfitIndex).ToArray();
    }

    public bool TryReserveGroup(IReadOnlyList<AutomaticMt5Order> orders)
    {
        if (orders.Count == 0 || orders.Any(order => order.Source.Key != orders[0].Source.Key))
            throw new ArgumentException("Orders must share one source.", nameof(orders));
        lock (_gate)
        {
            if (_orders.Any(item => item.Source.Key == orders[0].Source.Key)) return false;
            _orders.AddRange(orders);
            PersistLocked();
        }
        Changed?.Invoke();
        return true;
    }

    public bool TryReserve(AutomaticMt5Order order)
    {
        lock (_gate)
        {
            if (_orders.Any(item => item.Source.Key == order.Source.Key)) return false;
            SaveLocked(order);
        }
        Changed?.Invoke();
        return true;
    }

    public void Save(AutomaticMt5Order order)
    {
        lock (_gate)
        {
            SaveLocked(order);
        }
        Changed?.Invoke();
    }

    private void SaveLocked(AutomaticMt5Order order)
    {
        _orders.RemoveAll(item => item.Id == order.Id);
        _orders.Add(order);
        PersistLocked();
    }

    private void PersistLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_orders));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Could not persist automatic MT5 order history.");
        }
    }
}
