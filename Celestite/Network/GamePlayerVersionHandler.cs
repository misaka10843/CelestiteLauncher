using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Celestite.Utils;
using ZeroLog;

namespace Celestite.Network;

internal sealed partial class GamePlayerVersionHandler(HttpMessageHandler manifestTransport) : DelegatingHandler
{
    private const string ManifestUrl = "https://dlapp-dmmgameplayer.games.dmm.com/latest.yml";
    private static readonly Log Logger = LogManager.GetLogger("DmmGamePlayerVersion");
    private readonly HttpClient _manifestClient = new(manifestTransport)
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 32 * 1024
    };
    private readonly object _refreshLock = new();
    private Task? _refresh;
    private DateTimeOffset _refreshAfter;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { Scheme: "https", IsDefaultPort: true, Host: "apidgp-gameplayer.games.dmm.com" })
        {
            if (OperatingSystem.IsWindows())
                await GetRefreshTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            var version = SystemInfoUtils.AppConfigProtocolVersion;
            request.Headers.Remove("Client-version");
            request.Headers.TryAddWithoutValidation("Client-version", version);
            if (request.Headers.UserAgent.ToString().StartsWith("DMMGamePlayer5-", StringComparison.Ordinal))
            {
                request.Headers.UserAgent.Clear();
                request.Headers.TryAddWithoutValidation("User-Agent", SystemInfoUtils.FormatGamePlayerUserAgent(version));
            }
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private Task GetRefreshTask()
    {
        lock (_refreshLock)
        {
            if (_refresh is { IsCompleted: false })
                return _refresh;
            if (DateTimeOffset.UtcNow >= _refreshAfter)
                _refresh = RefreshAsync();
            return _refresh ?? Task.CompletedTask;
        }
    }

    private async Task RefreshAsync()
    {
        var refreshInterval = TimeSpan.FromMinutes(5);
        try
        {
            var manifest = await _manifestClient.GetStringAsync(ManifestUrl).ConfigureAwait(false);
            var versionField = VersionField().Match(manifest);
            if (!Version.TryParse(versionField.Groups[1].Value, out var version))
                throw new FormatException("The DMM update manifest has no valid Windows version.");

            if (version >= Version.Parse(SystemInfoUtils.AppConfigProtocolVersion))
                SystemInfoUtils.AppConfigProtocolVersion = version.ToString();
            refreshInterval = TimeSpan.FromHours(1);
            Logger.Info($"DMM client version {SystemInfoUtils.AppConfigProtocolVersion} (official manifest: {version.ToString()}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or FormatException)
        {
            Logger.Warn($"DMM version check failed ({ex.GetType().Name}). Using {SystemInfoUtils.AppConfigProtocolVersion}.");
        }
        finally
        {
            lock (_refreshLock)
                _refreshAfter = DateTimeOffset.UtcNow + refreshInterval;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _manifestClient.Dispose();
        base.Dispose(disposing);
    }

    [GeneratedRegex(@"(?m)^version:[ \t]*([0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9})[ \t]*\r?$")]
    private static partial Regex VersionField();
}
