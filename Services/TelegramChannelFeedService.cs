using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using TL;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class TelegramChannelFeedService : BackgroundService
{
    private const int TelegramHistoryPageSize = 100;
    private static readonly Regex GoldSniperPattern = CreateSignalPattern(@"SNIPER");
    private static readonly Regex XauUsdPattern = CreateSignalPattern(@"\bXAUUSD\b");
    private static readonly Regex DirectionPattern = CreateSignalPattern(@"\b(?:BUY|SELL)\b");
    private static readonly Regex EntryPattern = CreateSignalPattern(@"\bEntry\s*:\s*\*?\s*\d+(?:[.,]\d+)?(?:\s*[-–—+]\s*|\s+)\d+(?:[.,]\d+)?");
    private static readonly Regex DisplayEntryPattern = CreateSignalPattern(@"\bEntry\s*:\s*\*?\s*\d+(?:[.,]\d+)?(?:\s*[-–—+]\s*|\s+)\d+(?:[.,]\d+)?");
    private static readonly Regex StopLossPattern = CreateSignalPattern(@"\bSL\s*:\s*\*?\s*\d+(?:[.,]\d+)?");
    private static readonly Regex FirstTakeProfitPattern = CreateSignalPattern(@"\bTP\s*1\s*:\s*\*?\s*\d+(?:[.,]\d+)?");
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<TelegramChannelFeedService> _logger;
    private readonly TelegramMt5AutoTrader _autoTrader;
    private readonly PublicationOrderStatusService _orderStatuses;
    private readonly AutomaticMt5OrderJournal _orderJournal;
    private readonly AutomaticMt5ActionLog _actionLog;
    private readonly object _snapshotLock = new();
    private readonly ConcurrentDictionary<string, TelegramChannelPost> _posts = new(StringComparer.Ordinal);
    private readonly Dictionary<long, ChatBase> _channels = [];
    private readonly HashSet<long> _configuredChannelIds;
    private readonly string _apiHash;
    private readonly string _phoneNumber;
    private readonly string _sessionPath;
    private readonly int _apiId;
    private readonly int _maxPostsPerChannel;
    private DateTimeOffset _automaticSignalCutoffUtc;
    private TelegramFeedSnapshot _snapshot = TelegramFeedSnapshot.NotConfigured;
    private TaskCompletionSource<string>? _pendingLoginInput;
    private WTelegram.Client? _client;

    public TelegramChannelFeedService(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<TelegramChannelFeedService> logger,
        TelegramMt5AutoTrader autoTrader,
        PublicationOrderStatusService orderStatuses,
        AutomaticMt5OrderJournal orderJournal,
        AutomaticMt5ActionLog actionLog)
    {
        _configuration = configuration;
        _environment = environment;
        _logger = logger;
        _autoTrader = autoTrader;
        _orderStatuses = orderStatuses;
        _orderJournal = orderJournal;
        _actionLog = actionLog;
        _apiId = int.TryParse(configuration["Telegram:ApiId"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var apiId)
            ? apiId
            : 0;
        _apiHash = configuration["Telegram:ApiHash"]?.Trim() ?? string.Empty;
        _phoneNumber = configuration["Telegram:PhoneNumber"]?.Trim() ?? string.Empty;
        _configuredChannelIds = configuration.GetSection("Telegram:ChannelIds")
            .Get<long[]>()?
            .Select(NormalizeChannelId)
            .Where(id => id > 0)
            .ToHashSet() ?? [];
        _sessionPath = ResolveSessionPath(configuration["Telegram:SessionPath"]);
        _maxPostsPerChannel = Math.Clamp(configuration.GetValue("Telegram:MaxPostsPerChannel", 10), 1, 1000);
    }

    public event Action? Changed;

    public TelegramFeedSnapshot Snapshot
    {
        get
        {
            lock (_snapshotLock)
                return _snapshot;
        }
    }

    public bool SubmitLoginInput(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        TaskCompletionSource<string>? completion;
        lock (_snapshotLock)
        {
            completion = _pendingLoginInput;
            _pendingLoginInput = null;
        }

        if (completion?.TrySetResult(value.Trim()) != true)
            return false;

        PublishSnapshot(Snapshot with
        {
            PendingInputKey = null,
            PendingInputLabel = null,
            PendingInputIsSecret = false,
            Message = "Потвърждаваме данните за вход…"
        });
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _automaticSignalCutoffUtc = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (!IsConfigured())
        {
            PublishSnapshot(TelegramFeedSnapshot.NotConfigured);
            return;
        }

        PublishSnapshot(new TelegramFeedSnapshot(
            true,
            false,
            "connecting",
            "Свързване с Client API…",
            null,
            null,
            false,
            []));

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
            WTelegram.Helpers.Log = (level, message) => _logger.Log((LogLevel)Math.Clamp(level, 0, (int)LogLevel.None), "Client: {Message}", message);
            _client = new WTelegram.Client(GetClientConfiguration);
            _client.WithUpdateManager(HandleUpdateAsync);

            var user = await _client.LoginUserIfNeeded();
            if (stoppingToken.IsCancellationRequested)
                return;

            var name = user.username is { Length: > 0 } username
                ? $"@{username}"
                : string.Join(' ', new[] { user.first_name, user.last_name }.Where(part => !string.IsNullOrWhiteSpace(part)));
            PublishSnapshot(new TelegramFeedSnapshot(
                true,
                true,
                "connected",
                $"Влязъл потребителски акаунт {name} · наблюдавани канали: {_configuredChannelIds.Count}.",
                null,
                null,
                false,
                []));

            await LoadRecentPostsAsync(stoppingToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Channel feed stopped after a connection error.");
            PublishSnapshot(Snapshot with
            {
                IsConnected = false,
                Status = "error",
                PendingInputKey = null,
                PendingInputLabel = null,
                PendingInputIsSecret = false,
                Message = GetUserFacingError(exception)
            });
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<string>? pendingInput;
        lock (_snapshotLock)
        {
            pendingInput = _pendingLoginInput;
            _pendingLoginInput = null;
        }
        pendingInput?.TrySetCanceled();

        await base.StopAsync(cancellationToken);

        if (_client is not null)
            await _client.DisposeAsync();
    }

    private bool IsConfigured() =>
        _apiId > 0 &&
        !string.IsNullOrWhiteSpace(_apiHash) &&
        !string.IsNullOrWhiteSpace(_phoneNumber) &&
        _configuredChannelIds.Count > 0;

    private string? GetClientConfiguration(string key) => key switch
    {
        "api_id" => _apiId.ToString(CultureInfo.InvariantCulture),
        "api_hash" => _apiHash,
        "phone_number" => _phoneNumber,
        "session_pathname" => _sessionPath,
        "verification_code" => _configuration["Telegram:VerificationCode"] is { Length: > 0 } verificationCode
            ? verificationCode.Trim()
            : RequestLoginInput(key),
        "password" or "email" or "email_verification_code" or "first_name" or "last_name" => RequestLoginInput(key),
        _ => null
    };

    private string RequestLoginInput(string key)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_snapshotLock)
            _pendingLoginInput = completion;

        var (label, isSecret) = key switch
        {
            "verification_code" => ("Кодът за вход от Telegram", false),
            "password" => ("Паролата за двустепенна проверка", true),
            "email" => ("Имейл адресът за проверка", false),
            "email_verification_code" => ("Кодът, изпратен на имейла", false),
            "first_name" => ("Собствено име за Telegram регистрация", false),
            "last_name" => ("Фамилия за Telegram регистрация", false),
            _ => ("Данни за вход в Telegram", false)
        };

        PublishSnapshot(Snapshot with
        {
            IsConfigured = true,
            Status = "login-required",
            Message = "Въведете поисканата информация, за да завършите отделната потребителска сесия.",
            PendingInputKey = key,
            PendingInputLabel = label,
            PendingInputIsSecret = isSecret
        });

        try
        {
            return completion.Task.GetAwaiter().GetResult();
        }
        finally
        {
            lock (_snapshotLock)
            {
                if (ReferenceEquals(_pendingLoginInput, completion))
                    _pendingLoginInput = null;
            }
        }
    }

    private async Task LoadRecentPostsAsync(CancellationToken cancellationToken)
    {
        if (_client is null)
            return;

        var chats = await _client.Messages_GetAllChats();
        foreach (var channelId in _configuredChannelIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!chats.chats.TryGetValue(channelId, out var chat) || !chat.IsActive)
            {
                _logger.LogWarning("Configured channel {ChannelId} was not found in the signed-in account's dialogs.", channelId);
                continue;
            }

            _channels[channelId] = chat;
            InputPeer peer = chat;
            var loadedMessageCount = 0;
            var offsetId = 0;
            while (loadedMessageCount < _maxPostsPerChannel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var limit = Math.Min(TelegramHistoryPageSize, _maxPostsPerChannel - loadedMessageCount);
                var history = await _client.Messages_GetHistory(peer, offset_id: offsetId, limit: limit);
                var messages = history.Messages.OfType<Message>().ToArray();
                if (messages.Length == 0)
                    break;

                foreach (var message in messages.OrderBy(item => item.date))
                    SaveMessage(channelId, chat.Title ?? $"Канал {channelId}", message, publishSnapshot: false);

                loadedMessageCount += messages.Length;
                var oldestMessageId = messages.Min(message => message.ID);
                if (messages.Length < limit || oldestMessageId <= 0 || oldestMessageId == offsetId)
                    break;

                offsetId = oldestMessageId;
            }
        }

        PublishSnapshot(Snapshot with
        {
            Posts = _posts.Values.OrderByDescending(item => item.PostedAtUtc).ToArray(),
            Message = _channels.Count == 0
                ? "Сесията е активна, но зададените ChannelIds не са намерени сред каналите на акаунта. Проверете ID-тата и членството му."
                : $"Активни тунели: {_channels.Count} · Позиции: {_posts.Count}."
        });
    }

    private async Task HandleUpdateAsync(Update update)
    {
        var isNewTelegramMessage = update is UpdateNewChannelMessage or UpdateNewMessage;
        Message? message = update switch
        {
            UpdateNewChannelMessage { message: Message newChannelMessage } => newChannelMessage,
            UpdateNewMessage { message: Message newMessage } => newMessage,
            UpdateEditChannelMessage { message: Message editedChannelMessage } => editedChannelMessage,
            UpdateEditMessage { message: Message editedMessage } => editedMessage,
            _ => null
        };
        if (message is null)
            return;

        var channelId = message.peer_id switch
        {
            PeerChannel peerChannel => NormalizeChannelId(peerChannel.channel_id),
            PeerChat peerChat => NormalizeChannelId(peerChat.chat_id),
            _ => 0
        };
        if (!_configuredChannelIds.Contains(channelId))
            return;

        if (!_channels.TryGetValue(channelId, out var chat))
        {
            var dialogs = await _client!.Messages_GetAllChats();
            if (!dialogs.chats.TryGetValue(channelId, out chat))
                return;
            _channels[channelId] = chat;
        }

        var newPost = SaveMessage(channelId, chat.Title ?? $"Канал {channelId}", message);
        var postKey = $"{channelId}:{message.ID}";
        if (newPost is not null && isNewTelegramMessage && !IsTradeSignalPost(newPost.Text))
        {
            var reason = "Форматът на Entry не отговаря на условията за автоматична заявка.";
            _orderStatuses.Set(postKey, "skipped", reason);
            _actionLog.Write("publication_skipped", newPost, manual: false,
                details: new { stage = "signal_filter", reason });
        }
        else if (!isNewTelegramMessage && _posts.TryGetValue(postKey, out var editedPost) && !_orderJournal.HasOrder(postKey))
        {
            var reason = "Публикацията е редактирана. Редакциите не се изпращат автоматично.";
            _orderStatuses.Set(postKey, "skipped", reason);
            _actionLog.Write("publication_edit_ignored", editedPost, manual: false,
                details: new { stage = "telegram_update_filter", reason });
        }
        if (isNewTelegramMessage && newPost is not null && IsTradeSignalPost(newPost.Text))
        {
            if (newPost.PostedAtUtc < _automaticSignalCutoffUtc)
            {
                var reason = "Сигналът е публикуван преди стартирането на приложението и няма да се изпрати автоматично.";
                _orderStatuses.Set(postKey, "skipped", reason);
                _actionLog.Write("publication_before_start_ignored", newPost, manual: false,
                    details: new { stage = "startup_cutoff", reason, cutoffUtc = _automaticSignalCutoffUtc });
                return;
            }

            var ticket = await _autoTrader.TryOpenPositionAsync(newPost);
            if (ticket is > 0)
                PublishMt5Ticket(newPost.Key, ticket.Value);
        }
    }

    private TelegramChannelPost? SaveMessage(long channelId, string channelTitle, Message message, bool publishSnapshot = true)
    {
        var text = RemoveGoldSniperPrefix(TelegramSignalText.Normalize(message.message?.Trim() ?? string.Empty));
        var postKey = $"{channelId}:{message.ID}";
        if (!IsSignalPost(text))
        {
            if (publishSnapshot && _posts.TryRemove(postKey, out _))
                PublishSnapshot(Snapshot with { Posts = _posts.Values.OrderByDescending(item => item.PostedAtUtc).ToArray() });
            else if (!publishSnapshot)
                _posts.TryRemove(postKey, out _);
            return null;
        }

        var postedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(message.date, DateTimeKind.Utc));
        var post = new TelegramChannelPost(
            postKey,
            channelId,
            channelTitle,
            message.ID,
            postedAtUtc,
            text);
        if (!publishSnapshot && !_orderJournal.HasOrder(postKey) &&
            _orderStatuses.Get(postKey) is { State: "skipped" } previous &&
            (previous.Reason == "Липсва еднозначна посока BUY или SELL." ||
             previous.Reason == "Форматът на Entry не отговаря на условията за автоматична заявка.") &&
            IsTradeSignalPost(text) && TelegramMt5AutoTrader.TryReadOrderLevels(text, out _, out _, out _, out _))
        {
            _orderStatuses.Set(postKey, "skipped", "Предишната обработка е пропуснала сигнала. Използвайте „Отвори позиция“ за текуща проверка.");
        }
        var isNewPost = _posts.TryAdd(post.Key, post);
        if (!isNewPost)
            _posts.AddOrUpdate(
                post.Key,
                post,
                (_, existing) => post with { Mt5Ticket = existing.Mt5Ticket });

        var channelPosts = _posts.Values
            .Where(item => item.ChannelId == channelId)
            .OrderByDescending(item => item.PostedAtUtc)
            .Take(_maxPostsPerChannel)
            .Select(item => item.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var key in _posts.Keys.Where(key => key.StartsWith($"{channelId}:", StringComparison.Ordinal) && !channelPosts.Contains(key)))
            _posts.TryRemove(key, out _);

        var posts = _posts.Values.OrderByDescending(item => item.PostedAtUtc).ToArray();
        if (publishSnapshot)
            PublishSnapshot(Snapshot with { Posts = posts });

        return publishSnapshot && isNewPost ? post : null;
    }

    private void PublishMt5Ticket(string postKey, long ticket)
    {
        while (_posts.TryGetValue(postKey, out var post))
        {
            var updatedPost = post with { Mt5Ticket = ticket };
            if (!_posts.TryUpdate(postKey, updatedPost, post))
                continue;

            PublishSnapshot(Snapshot with
            {
                Posts = _posts.Values.OrderByDescending(item => item.PostedAtUtc).ToArray()
            });
            return;
        }
    }

    public static string RemoveGoldSniperPrefix(string text) =>
        GoldSniperPattern.Replace(text, string.Empty, 1).TrimStart();

    public static bool IsSignalPost(string text) => IsNormalizedSignalPost(TelegramSignalText.Normalize(text));

    private static bool IsNormalizedSignalPost(string text) =>
        XauUsdPattern.IsMatch(text) &&
        DirectionPattern.IsMatch(text) &&
        DisplayEntryPattern.IsMatch(text) &&
        StopLossPattern.IsMatch(text) &&
        FirstTakeProfitPattern.IsMatch(text);

    private static bool IsTradeSignalPost(string text) =>
        XauUsdPattern.IsMatch(text) &&
        DirectionPattern.IsMatch(text) &&
        EntryPattern.IsMatch(text) &&
        StopLossPattern.IsMatch(text) &&
        FirstTakeProfitPattern.IsMatch(text);

    private static Regex CreateSignalPattern(string pattern) => new(
        pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private void PublishSnapshot(TelegramFeedSnapshot snapshot)
    {
        lock (_snapshotLock)
            _snapshot = snapshot;
        Changed?.Invoke();
    }

    private static long NormalizeChannelId(long channelId)
    {
        if (channelId == long.MinValue)
            return 0;

        var absoluteId = Math.Abs(channelId);
        if (channelId < 0)
        {
            var idText = absoluteId.ToString(CultureInfo.InvariantCulture);
            if (idText.StartsWith("100", StringComparison.Ordinal) &&
                long.TryParse(idText.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var normalizedId))
                return normalizedId;
        }

        return absoluteId;
    }

    private string ResolveSessionPath(string? configuredPath)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("data", "telegram", "WTelegram.session")
            : configuredPath.Trim();
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_environment.ContentRootPath, path));
    }

    private static string GetUserFacingError(Exception exception)
    {
        var message = exception.Message;
        if (message.Contains("API_ID_INVALID", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("API_HASH_INVALID", StringComparison.OrdinalIgnoreCase))
            return "API настройките са невалидни. Проверете ApiId и ApiHash в appsettings.json.";
        if (message.Contains("PHONE_NUMBER_INVALID", StringComparison.OrdinalIgnoreCase))
            return "Телефонният номер е невалиден. Използвайте международен формат, например +359… .";
        if (message.Contains("CHANNEL_INVALID", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("CHANNEL_PRIVATE", StringComparison.OrdinalIgnoreCase))
            return "Каналът не е достъпен за акаунта. Проверете ID-то и дали акаунтът е член на канала.";
        return "Връзката не се получи. Проверете настройките и логовете на приложението.";
    }
}
