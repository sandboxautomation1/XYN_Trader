using System.Text.Json;

namespace XYN_Trader.Services;

public sealed class AutomaticMt5RiskPolicySettingsService
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<AutomaticMt5RiskPolicySettingsService> _logger;
    private AutomaticMt5RiskPolicy _current;

    public AutomaticMt5RiskPolicySettingsService(
        IWebHostEnvironment environment,
        IConfiguration configuration,
        ILogger<AutomaticMt5RiskPolicySettingsService> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "automatic-mt5-risk-policy.json");
        _logger = logger;
        _current = AutomaticMt5RiskPolicy.FromConfiguration(configuration);
        try
        {
            if (File.Exists(_path))
            {
                var saved = JsonSerializer.Deserialize<AutomaticMt5RiskPolicy>(File.ReadAllText(_path));
                if (saved is not null && saved.Validate() is null)
                    _current = saved;
                else
                    _logger.LogWarning("Saved automatic MT5 risk policy was invalid; using configured defaults.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not load automatic MT5 risk policy; configured defaults are active.");
        }
    }

    public event Action? Changed;

    public AutomaticMt5RiskPolicy Current
    {
        get { lock (_gate) return _current; }
    }

    public void Save(AutomaticMt5RiskPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Validate() is { } validationError)
            throw new ArgumentException(validationError, nameof(policy));

        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(policy));
            File.Move(_path + ".tmp", _path, overwrite: true);
            _current = policy;
        }
        Changed?.Invoke();
    }
}
