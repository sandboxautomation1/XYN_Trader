using System.Text.Json;

namespace XYN_Trader.Services;

public sealed class AccountSettingsService
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly ILogger<AccountSettingsService> _logger;
    private decimal? _riskPercent;

    public AccountSettingsService(IWebHostEnvironment environment, ILogger<AccountSettingsService> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "account-settings.json");
        _logger = logger;
        try
        {
            if (File.Exists(_path))
            {
                var settings = JsonSerializer.Deserialize<AccountSettings>(File.ReadAllText(_path));
                if (settings is not null && IsValid(settings.RiskPercent))
                    _riskPercent = settings.RiskPercent;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not load account settings. Automatic orders remain disabled.");
        }
    }

    public decimal? RiskPercent
    {
        get { lock (_gate) return _riskPercent; }
    }

    public static bool IsValid(decimal percent) => percent >= 0.01m && percent <= 100m;

    public void Save(decimal percent)
    {
        if (!IsValid(percent))
            throw new ArgumentOutOfRangeException(nameof(percent));

        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporaryPath = _path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new AccountSettings(percent)));
            File.Move(temporaryPath, _path, overwrite: true);
            _riskPercent = percent;
        }
    }

    private sealed record AccountSettings(decimal RiskPercent);
}
