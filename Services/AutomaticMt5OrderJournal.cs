using System.Text.Json;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed record AutomaticMt5Order(
    Guid Id, DateTimeOffset CreatedAtUtc, TelegramChannelPost Source,
    string Symbol, string Side, decimal Volume, decimal StopLoss, decimal TakeProfit,
    string Status, long? Ticket);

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

    public void Save(AutomaticMt5Order order)
    {
        lock (_gate)
        {
            _orders.RemoveAll(item => item.Id == order.Id);
            _orders.Add(order);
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
        Changed?.Invoke();
    }
}
