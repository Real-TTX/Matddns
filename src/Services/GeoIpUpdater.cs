namespace Matddns.Services;

/// <summary>
/// Keeps the country database of the region block current: while the block is on it downloads DB-IP Lite when it is missing or a new month is out
/// (<see cref="GeoIpService.IsDue"/>), checked at the start, every hour and right after a setting changed; while it is off the file is closed and nothing is
/// downloaded. A failed download keeps the database that was there and is tried again an hour later.
/// </summary>
public sealed class GeoIpUpdater : BackgroundService
{
    private readonly ConfigService _config;
    private readonly GeoIpService _geo;
    private readonly LogService _log;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public GeoIpUpdater(ConfigService config, GeoIpService geo, LogService log)
    {
        _config = config;
        _geo = geo;
        _log = log;
        config.Changed += () =>
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastFailure = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_config.Read(c => c.Settings.RegionBlock.Enabled)) _geo.Close();
                else if (_geo.IsDue(DateTime.UtcNow) && DateTime.UtcNow - lastFailure >= TimeSpan.FromHours(1))
                {
                    var problem = await _geo.DownloadAsync(stoppingToken);
                    if (problem == null) _log.Log(LogLevel.Info, "region", $"country database updated ({_geo.DatabaseType}, built {_geo.BuildDate:yyyy-MM-dd})");
                    else
                    {
                        lastFailure = DateTime.UtcNow;
                        _log.Log(LogLevel.Error, "region", problem);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.Log(LogLevel.Error, "region", $"country database: {ex.Message}"); }

            try { await _wake.WaitAsync(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
