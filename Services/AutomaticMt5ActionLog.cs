using System.Text;
using System.Text.Json;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class AutomaticMt5ActionLog
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ILogger<AutomaticMt5ActionLog> _logger;

    public AutomaticMt5ActionLog(IWebHostEnvironment environment, ILogger<AutomaticMt5ActionLog> logger)
    {
        _path = Path.Combine(environment.ContentRootPath, "data", "automatic-mt5-actions.jsonl");
        _logger = logger;
    }

    public void Write(string action, TelegramChannelPost source, bool manual, object? details = null)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                action,
                sourceKey = source.Key,
                origin = manual ? "manual" : "automatic",
                details
            }, SerializerOptions);
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.WriteLine(line);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Could not append to the automatic MT5 action log.");
        }
    }
}
