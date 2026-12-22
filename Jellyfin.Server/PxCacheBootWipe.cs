using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server
{
    /// <summary>
    /// PXcache: boot-wipe trigger (ported from the 13.0 nightly r19 line).
    /// TranscodeManager's constructor clears the transcode cache (deleting
    /// non-preserved segments at delete-encoded-media-cache time), but
    /// resolving the manager is lazy, so the wipe used to wait for the first
    /// real transcode. Resolving <see cref="ITranscodeManager"/> from DI here
    /// runs the wipe at startup — the first playback therefore starts from a
    /// predictable, wiped cache.
    /// </summary>
    public sealed class PxCacheBootWipe : IHostedService
    {
        private readonly IServiceProvider _provider;
        private readonly ILogger<PxCacheBootWipe> _logger;

        /// <summary>Initializes a new instance of the <see cref="PxCacheBootWipe"/> class.</summary>
        /// <param name="provider">Service provider used to resolve the TranscodeManager.</param>
        /// <param name="logger">The logger.</param>
        public PxCacheBootWipe(IServiceProvider provider, ILogger<PxCacheBootWipe> logger)
        {
            _provider = provider;
            _logger = logger;
        }

        /// <summary>Trigger the TranscodeManager boot wipe via a singleton resolve.</summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A completed task (the wipe runs synchronously).</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                // Singleton resolve → constructs TranscodeManager → runs its
                // DeleteEncodedMediaCache boot-wipe pass now, not on first play.
                _ = _provider.GetRequiredService<ITranscodeManager>();
                _logger.LogInformation("PXcache: startup boot wipe complete (TranscodeManager resolved)");
            }
            catch (Exception ex)
            {
                // Never block server startup over the wipe; the lazy path still wipes later.
                _logger.LogWarning(ex, "PXcache: startup boot wipe could not resolve TranscodeManager");
            }

            return Task.CompletedTask;
        }

        /// <summary>No-op: nothing to clean up at shutdown.</summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
