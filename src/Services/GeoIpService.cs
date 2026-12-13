using System.IO.Compression;
using System.Net;
using MaxMind.Db;

namespace Matddns.Services;

/// <summary>
/// The country of an address, for the region block: a MaxMind DB file (<c>.mmdb</c>) with <c>country.iso_code</c>, by default the free
/// <b>DB-IP IP to Country Lite</b> (CC BY 4.0, "IP Geolocation by DB-IP", https://db-ip.com), which Matddns downloads once a month to
/// <c>/data/geoip/dbip-country-lite.mmdb</c> while the region block is on. <c>MATDDNS_GEOIP_DB</c> names a file of one's own instead (a GeoLite2 Country
/// works too); Matddns then never downloads anything. The file is memory-mapped and only opened while the region block is on.
/// </summary>
public sealed class GeoIpService : IDisposable
{
    public const string PathVariable = "MATDDNS_GEOIP_DB";

    /// <summary>The monthly file of DB-IP Lite (the month in <c>yyyy-MM</c>).</summary>
    public const string DownloadUrl = "https://download.db-ip.com/free/dbip-country-lite-{0}.mmdb.gz";

    /// <summary>The largest download and the largest file it may unpack to.</summary>
    private const long MaxDownloadBytes = 64L * 1024 * 1024;
    private const long MaxFileBytes = 256L * 1024 * 1024;

    private readonly IHttpClientFactory _http;
    private readonly object _lock = new();
    private Reader? _reader;
    private string? _error;

    public GeoIpService(PathOptions paths, IHttpClientFactory http)
    {
        _http = http;
        var own = Environment.GetEnvironmentVariable(PathVariable);
        External = !string.IsNullOrWhiteSpace(own);
        FilePath = External ? own!.Trim() : Path.Combine(paths.DataDir, "geoip", "dbip-country-lite.mmdb");
    }

    /// <summary>The database file.</summary>
    public string FilePath { get; }

    /// <summary>True when <c>MATDDNS_GEOIP_DB</c> names the file: it is never downloaded or replaced.</summary>
    public bool External { get; }

    /// <summary>When the database was built (from the file), or null when none is open.</summary>
    public DateTime? BuildDate
    {
        get { lock (_lock) return _reader?.Metadata.BuildDate; }
    }

    /// <summary>What kind of database it is (<c>DBIP-Country-Lite</c>), or null.</summary>
    public string? DatabaseType
    {
        get { lock (_lock) return _reader?.Metadata.DatabaseType; }
    }

    /// <summary>Why the database could not be opened or downloaded last time, or null.</summary>
    public string? Error
    {
        get { lock (_lock) return _error; }
    }

    /// <summary>Whether a database is open (opens the file on the first call).</summary>
    public bool IsAvailable
    {
        get
        {
            lock (_lock)
            {
                if (_reader == null) OpenLocked();
                return _reader != null;
            }
        }
    }

    /// <summary>
    /// The country of <paramref name="address"/> (ISO code, upper case), null when the database does not know it. Throws
    /// <see cref="InvalidOperationException"/> when no database can be opened: the caller refuses then (fail closed).
    /// </summary>
    public string? CountryOf(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        lock (_lock)
        {
            if (_reader == null) OpenLocked();
            if (_reader == null) throw new InvalidOperationException(_error ?? "No country database.");
            // An IPv6 address in an IPv4-only database has no country.
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && _reader.Metadata.IPVersion == 4) return null;
            return _reader.Find<CountryRecord>(address)?.IsoCode?.ToUpperInvariant();
        }
    }

    /// <summary>Closes the database (the region block was switched off): it costs nothing while it is not needed.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _reader?.Dispose();
            _reader = null;
        }
    }

    /// <summary>
    /// True when the downloaded database should be fetched again: it is missing, or it was built in an earlier month and DB-IP has had two days to publish
    /// the new one. Never for <see cref="External"/>.
    /// </summary>
    public bool IsDue(DateTime now)
    {
        if (External) return false;
        if (!File.Exists(FilePath)) return true;
        var built = BuildDate ?? File.GetLastWriteTimeUtc(FilePath);
        return (built.Year, built.Month) != (now.Year, now.Month) && now.Day >= 3;
    }

    /// <summary>
    /// Downloads the current DB-IP Lite file (the month before when this month's is not out yet), checks that it opens and knows a well-known address,
    /// and puts it in place atomically. Answers null or what went wrong; the database that was there stays in use when it fails.
    /// </summary>
    public async Task<string?> DownloadAsync(CancellationToken ct)
    {
        if (External) return $"{PathVariable} names the database; Matddns does not download one.";

        // One download at a time: saving the region block starts one and "Download the database now" another; both write the same temporary file.
        await _download.WaitAsync(ct);
        try { return await DownloadLockedAsync(ct); }
        finally { _download.Release(); }
    }

    private readonly SemaphoreSlim _download = new(1, 1);

    private async Task<string?> DownloadLockedAsync(CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(folder);
        var tmp = FilePath + ".download";
        string? problem = null;
        var now = DateTime.UtcNow;
        foreach (var month in new[] { now, now.AddMonths(-1) })
        {
            problem = await TryDownloadAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, DownloadUrl, month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)), tmp, ct);
            if (problem == null) break;
        }

        if (problem == null)
        {
            lock (_lock)
            {
                _reader?.Dispose();
                _reader = null;
                File.Move(tmp, FilePath, overwrite: true);
                OpenLocked();
                problem = _error;
            }
        }

        if (problem != null)
        {
            lock (_lock) _error = problem;
            try { File.Delete(tmp); } catch (IOException) { }
        }
        return problem;
    }

    private async Task<string?> TryDownloadAsync(string url, string tmp, CancellationToken ct)
    {
        try
        {
            var client = _http.CreateClient("geoip");
            client.Timeout = TimeSpan.FromMinutes(2);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return $"DB-IP answered {(int)response.StatusCode} for {url}.";
            if (response.Content.Headers.ContentLength > MaxDownloadBytes) return "The download is larger than expected.";

            await using (var body = await response.Content.ReadAsStreamAsync(ct))
            await using (var gzip = new GZipStream(new LimitedStream(body, MaxDownloadBytes), CompressionMode.Decompress))
            await using (var file = File.Create(tmp))
                await new LimitedStream(gzip, MaxFileBytes).CopyToAsync(file, ct);

            // the file must be a country database that answers
            using var check = new Reader(tmp, FileAccessMode.Memory);
            if (check.Find<CountryRecord>(IPAddress.Parse("8.8.8.8"))?.IsoCode is not { Length: 2 })
                return "The downloaded file has no countries.";
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidDatabaseException or TaskCanceledException)
        {
            return $"The download failed: {ex.Message}";
        }
    }

    // under _lock
    private void OpenLocked()
    {
        if (!File.Exists(FilePath))
        {
            _error = External ? $"{FilePath} ({PathVariable}) does not exist." : "The country database has not been downloaded yet.";
            return;
        }

        try
        {
            _reader = new Reader(FilePath, FileAccessMode.MemoryMapped);
            _error = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDatabaseException or UnauthorizedAccessException)
        {
            _reader = null;
            _error = $"The country database cannot be read: {ex.Message}";
        }
    }

    public void Dispose() => Close();

    /// <summary>Only what the region block needs of a record: <c>country.iso_code</c> (the rest of the record is skipped).</summary>
    public sealed class CountryRecord
    {
        [Constructor]
        public CountryRecord([MapKey("country")] CountryPart? country) => IsoCode = country?.IsoCode;

        public string? IsoCode { get; }
    }

    public sealed class CountryPart
    {
        [Constructor]
        public CountryPart([MapKey("iso_code")] string? isoCode) => IsoCode = isoCode;

        public string? IsoCode { get; }
    }

    /// <summary>A stream that fails once more than <c>limit</c> bytes were read (a download or an unpacked file that is far too large).</summary>
    private sealed class LimitedStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));

        private int Count(int n)
        {
            _read += n;
            if (_read > limit) throw new InvalidDataException("The file is larger than expected.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
