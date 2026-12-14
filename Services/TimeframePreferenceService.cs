using Microsoft.JSInterop;

namespace XYN_Trader.Services;

public sealed class TimeframePreferenceService : IAsyncDisposable
{
    public static readonly string[] SupportedTimeframes = ["M1", "M5", "M15", "M30", "H1", "H4", "D1"];

    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private IJSObjectReference? _module;
    private bool _initialized;

    public string SelectedTimeframe { get; private set; } = "H1";

    public event Action? Changed;

    public static string Normalize(string? timeframe) =>
        SupportedTimeframes.FirstOrDefault(value =>
            string.Equals(value, timeframe?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "H1";

    public static TimeSpan CandleDuration(string? timeframe) => Normalize(timeframe) switch
    {
        "M1" => TimeSpan.FromMinutes(1),
        "M5" => TimeSpan.FromMinutes(5),
        "M15" => TimeSpan.FromMinutes(15),
        "M30" => TimeSpan.FromMinutes(30),
        "H4" => TimeSpan.FromHours(4),
        "D1" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };

    public async Task InitializeAsync(IJSRuntime jsRuntime)
    {
        if (_initialized)
            return;

        await _initializationGate.WaitAsync();
        try
        {
            if (_initialized)
                return;

            _module = await jsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/timeframe-preference.js");
            var storedTimeframe = await _module.InvokeAsync<string?>("get");
            Apply(Normalize(storedTimeframe));
        }
        catch (JSException)
        {
            _module = null;
        }
        catch (InvalidOperationException)
        {
            _module = null;
        }
        finally
        {
            _initialized = true;
            _initializationGate.Release();
        }
    }

    public async Task SetAsync(string timeframe, IJSRuntime jsRuntime)
    {
        await InitializeAsync(jsRuntime);
        var normalizedTimeframe = Normalize(timeframe);
        if (string.Equals(SelectedTimeframe, normalizedTimeframe, StringComparison.Ordinal))
            return;

        Apply(normalizedTimeframe);
        if (_module is null)
            return;

        try
        {
            await _module.InvokeVoidAsync("set", normalizedTimeframe);
        }
        catch (JSException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Apply(string timeframe)
    {
        if (string.Equals(SelectedTimeframe, timeframe, StringComparison.Ordinal))
            return;

        SelectedTimeframe = timeframe;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _initializationGate.Dispose();
        if (_module is null)
            return;

        try
        {
            await _module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
    }
}
