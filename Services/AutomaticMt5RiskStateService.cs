using System.Text.Json;

namespace XYN_Trader.Services;

public sealed class AutomaticMt5RiskStateService
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<AutomaticMt5RiskStateService> _logger;
    private RiskState _state = new(0m, null, null);
    public event Action? Changed;

    public AutomaticMt5RiskStateService(
        IWebHostEnvironment environment,
        ILogger<AutomaticMt5RiskStateService> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "automatic-mt5-risk-state.json");
        _logger = logger;
        try
        {
            if (File.Exists(_path))
                _state = JsonSerializer.Deserialize<RiskState>(File.ReadAllText(_path)) ?? _state;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not load automatic MT5 risk state; new orders remain protected by live account limits.");
        }
    }

    public string? EmergencyStopReason
    {
        get { lock (_gate) return _state.EmergencyStopReason; }
    }

    public decimal ObserveEquity(decimal equity)
    {
        if (equity <= 0m)
            return 0m;

        var changed = false;
        decimal drawdownPercent;
        lock (_gate)
        {
            if (equity > _state.PeakEquity)
            {
                _state = _state with { PeakEquity = equity };
                PersistLocked();
                changed = true;
            }
            drawdownPercent = _state.PeakEquity <= 0m
                ? 0m
                : Math.Max(0m, (_state.PeakEquity - equity) / _state.PeakEquity * 100m);
        }
        if (changed) Changed?.Invoke();
        return drawdownPercent;
    }

    public void TriggerEmergencyStop(string reason)
    {
        var changed = false;
        lock (_gate)
        {
            if (_state.EmergencyStopReason is not null)
                return;
            _state = _state with
            {
                EmergencyStopReason = string.IsNullOrWhiteSpace(reason) ? "Непотвърден резултат от MT5." : reason,
                EmergencyStopAtUtc = DateTimeOffset.UtcNow
            };
            PersistLocked();
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    public void ClearEmergencyStop()
    {
        lock (_gate)
        {
            _state = _state with { EmergencyStopReason = null, EmergencyStopAtUtc = null };
            PersistLocked();
        }
        Changed?.Invoke();
    }

    private void PersistLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_state));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Could not persist automatic MT5 risk state.");
        }
    }

    private sealed record RiskState(decimal PeakEquity, string? EmergencyStopReason, DateTimeOffset? EmergencyStopAtUtc);
}
