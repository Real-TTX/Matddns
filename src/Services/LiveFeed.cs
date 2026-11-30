using System.Threading.Channels;

namespace Matddns.Services;

/// <summary>One event of the live feed: a new log entry (<see cref="Entry"/>) or "the state changed" (the dashboard reads itself again).</summary>
public sealed record LiveEvent(string Kind, LogEntry? Entry = null)
{
    public const string Log = "log";
    public const string State = "state";
}

/// <summary>
/// What the signed-in pages hear while they are open (<c>GET /live</c>, server-sent events): the Log page gets every new entry, the dashboard a short
/// "state" when a source, a rule or a setting changed. Nothing is kept: an event that no page listens to is gone. With the setting
/// <see cref="Models.AppSettings.LiveLogEnabled"/> off nothing is streamed and the open streams are closed.
/// </summary>
public sealed class LiveFeed
{
    /// <summary>Open streams at most (every one is a request that stays open); a page beyond that falls back to reloading.</summary>
    public const int MaxSubscribers = 32;

    /// <summary>Events one slow page may lag behind; older ones are dropped for it.</summary>
    private const int Buffer = 256;

    private readonly ConfigService _config;
    private readonly object _lock = new();
    private readonly List<Subscription> _subscriptions = new();

    public LiveFeed(ConfigService config)
    {
        _config = config;
        config.Changed += OnConfigChanged;
    }

    public bool Enabled => _config.Read(c => c.Settings.LiveLogEnabled);

    /// <summary>Open streams now.</summary>
    public int Count
    {
        get { lock (_lock) return _subscriptions.Count; }
    }

    /// <summary>A new stream, with the log entries when <paramref name="log"/>; null when the live feed is off or full. Dispose it when the page goes.</summary>
    public Subscription? Subscribe(bool log)
    {
        if (!Enabled) return null;
        lock (_lock)
        {
            if (_subscriptions.Count >= MaxSubscribers) return null;
            var channel = Channel.CreateBounded<LiveEvent>(new BoundedChannelOptions(Buffer)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
            var subscription = new Subscription(this, channel, log);
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    public void PublishLog(LogEntry entry) => Publish(new LiveEvent(LiveEvent.Log, entry), onlyLog: true);

    public void PublishState() => Publish(new LiveEvent(LiveEvent.State), onlyLog: false);

    private void Publish(LiveEvent e, bool onlyLog)
    {
        lock (_lock)
        {
            foreach (var s in _subscriptions)
                if (!onlyLog || s.WantsLog) s.Channel.Writer.TryWrite(e);
        }
    }

    private void OnConfigChanged()
    {
        if (Enabled)
        {
            PublishState();
            return;
        }

        // switched off: every open stream ends now
        lock (_lock)
        {
            foreach (var s in _subscriptions) s.Channel.Writer.TryComplete();
            _subscriptions.Clear();
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_lock) _subscriptions.Remove(subscription);
        subscription.Channel.Writer.TryComplete();
    }

    public sealed class Subscription : IDisposable
    {
        private readonly LiveFeed _feed;

        internal Subscription(LiveFeed feed, Channel<LiveEvent> channel, bool wantsLog)
        {
            _feed = feed;
            Channel = channel;
            WantsLog = wantsLog;
        }

        internal Channel<LiveEvent> Channel { get; }

        internal bool WantsLog { get; }

        public ChannelReader<LiveEvent> Reader => Channel.Reader;

        public void Dispose() => _feed.Remove(this);
    }
}
