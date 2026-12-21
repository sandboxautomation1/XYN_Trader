using System.Text.Json;

namespace XYN_Trader.Services;

public sealed record PublicationOrderStatus(string State, string Reason);

public sealed class PublicationOrderStatusService
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<PublicationOrderStatusService> _logger;
    private Dictionary<string, PublicationOrderStatus> _statuses = new(StringComparer.Ordinal);
    public event Action? Changed;

    public PublicationOrderStatusService(IWebHostEnvironment environment, ILogger<PublicationOrderStatusService> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "publication-order-status.json");
        _logger = logger;
        try
        {
            if (File.Exists(_path))
                _statuses = JsonSerializer.Deserialize<Dictionary<string, PublicationOrderStatus>>(File.ReadAllText(_path)) ?? new();
            foreach (var key in _statuses.Keys.ToArray())
                if (_statuses[key].State == "processing")
                    _statuses[key] = new("skipped", "Обработката е прекъсната при рестарт преди изпращане.");
                else if (_statuses[key].State == "pending")
                    _statuses[key] = new("unknown", "Приложението е рестартирано без потвърден отговор. Проверете MT5.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not load publication order statuses.");
        }
    }

    public PublicationOrderStatus? Get(string key)
    {
        lock (_gate) return _statuses.GetValueOrDefault(key);
    }

    public void Set(string key, string state, string reason)
    {
        lock (_gate)
        {
            _statuses[key] = new(state, reason);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_statuses));
                File.Move(_path + ".tmp", _path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(exception, "Could not persist publication order status.");
            }
        }
        Changed?.Invoke();
    }
}
