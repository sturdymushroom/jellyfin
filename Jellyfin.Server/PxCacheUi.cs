using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Server
{
    /// <summary>
    /// PXcache admin surface (12.4 port of the 13.0 nightly panel, minus the
    /// prime-host sections): GET /PXcache/Inventory (JSON, loopback-only) and
    /// GET /PXcache (HTML panel, loopback-only) — what is on disk, cache
    /// totals and the budget bar. Registered in <see cref="Startup"/>.
    /// </summary>
    public static class PxCacheUi
    {
        /// <summary>Default cache budget when PXCACHE_MAX_GB is unset or invalid (GiB).</summary>
        private const double PxDefaultMaxCacheGb = 5.0;

        /// <summary>PXcache: runtime cache budget (bytes, GiB) matching TranscodeManager's parser contract.</summary>
        private static (long Bytes, double Gb) PxCacheBudget()
        {
            var env = Environment.GetEnvironmentVariable("PXCACHE_MAX_GB");
            double gb = PxDefaultMaxCacheGb;
            if (!string.IsNullOrWhiteSpace(env))
            {
                if (!double.TryParse(env, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    || parsed < 0)
                {
                    parsed = PxDefaultMaxCacheGb;
                }

                gb = parsed;
            }

            return ((long)(gb * 1024L * 1024 * 1024), gb);
        }

        /// <summary>Full JSON inventory: cache totals and preserved VOD rows.</summary>
        /// <param name="services">Service provider.</param>
        /// <returns>JSON string for the loopback panel client.</returns>
        public static string BuildInventory(IServiceProvider services)
        {
            var config = services.GetRequiredService<IServerConfigurationManager>();
            var library = services.GetRequiredService<ILibraryManager>();

            var transcodeDir = config.GetTranscodePath();
            long totalBytes = 0;
            var vodCount = 0;
            var warmDiskRows = new List<(long Ticks, long Size, Guid? ItemId, string Path)>();
            if (Directory.Exists(transcodeDir))
            {
                foreach (var side in Directory.EnumerateFiles(transcodeDir, "*.pxvod", SearchOption.AllDirectories))
                {
                    vodCount++;
                    long size = 0;
                    long ticks = 0;
                    try
                    {
                        var line = File.ReadLines(side).FirstOrDefault();
                        if (line is not null)
                        {
                            var parts = line.Split('|');
                            if (parts.Length >= 2)
                            {
                                // Deliberate fire-and-forget parse: on a malformed field the
                                // zero initialized earlier stands, and the sidecar still counts.
                                _ = long.TryParse(parts[0], out ticks);
                                _ = long.TryParse(parts[1], out size);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // unreadable sidecar still counts once, with zeros
                    }

                    Guid? itemId = null;
                    try
                    {
                        var playlist = side[..^".pxvod".Length];
                        if (File.Exists(playlist))
                        {
                            var m = Regex.Match(
                                File.ReadAllText(playlist),
                                "Videos/([0-9a-f]{32})/hls1",
                                RegexOptions.IgnoreCase);
                            if (m.Success && Guid.TryParseExact(m.Groups[1].Value, "N", out var g))
                            {
                                itemId = g;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // mapping is best-effort
                    }

                    totalBytes += size;
                    warmDiskRows.Add((ticks, size, itemId, side));
                }
            }

            var (budgetBytes, budgetGb) = PxCacheBudget();

            string NameOf(Guid id)
            {
                try
                {
                    return library.GetItemById(id)?.Name ?? id.ToString("N");
                }
                catch (Exception)
                {
                    return id.ToString("N");
                }
            }

            var json = new System.Text.StringBuilder(4096);
            json.Append('{');
            json.Append("\"generated\":\"").Append(DateTime.UtcNow.ToString("o")).Append("\",");
            json.Append("\"cache\":{");
            json.Append("\"vodCount\":").Append(vodCount);
            json.Append(",\"totalBytes\":").Append(totalBytes);
            json.Append(",\"budgetBytes\":").Append(budgetBytes);
            json.Append(",\"budgetGb\":").Append(budgetGb.ToString("0.##", CultureInfo.InvariantCulture));
            json.Append("},");
            json.Append("\"warmDisk\":[");
            var i = 0;
            foreach (var row in warmDiskRows.OrderByDescending(r => r.Ticks))
            {
                if (i++ > 0)
                {
                    json.Append(',');
                }

                json.Append("{\"ticks\":").Append(row.Ticks)
                    .Append(",\"size\":").Append(row.Size)
                    .Append(",\"path\":\"").Append(JsonEncodedText.Encode(row.Path)).Append("\",\"itemId\":");
                if (row.ItemId is Guid itemId)
                {
                    json.Append('"').Append(JsonEncodedText.Encode(itemId.ToString("N")))
                        .Append("\",\"name\":\"").Append(JsonEncodedText.Encode(NameOf(itemId))).Append('"');
                }
                else
                {
                    json.Append("null");
                }

                json.Append('}');
            }

            json.Append("],\"prime\":\"disabled (not ported to 12.4)\"");
            json.Append('}');
            return json.ToString();
        }

        /// <summary>The loopback admin panel HTML (cache-only variant).</summary>
        /// <returns>The full HTML page.</returns>
        public static string PanelHtml() => """
            <!doctype html><html><head><meta charset="utf-8"><title>PXcache</title>
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <style>
              body{background:#0f1115;color:#e6e9ef;font:14px/1.45 -apple-system,Helvetica,Arial,sans-serif;margin:24px}
              h1{font-size:18px;margin:0 0 4px}.sub{color:#8a93a6;font-size:12px;margin-bottom:18px}
              h2{font-size:13px;text-transform:uppercase;letter-spacing:.08em;color:#9fb4d8;margin:22px 0 6px}
              table{border-collapse:collapse;width:100%;margin-bottom:8px}
              th,td{text-align:left;padding:5px 10px;border-bottom:1px solid #232735}
              th{color:#8a93a6;font-weight:600;font-size:12px}td.c{color:#8a93a6}
              .bar{height:10px;background:#232735;border-radius:6px;overflow:hidden;margin:6px 0 14px}
              .fill{height:100%;background:#69d1a5}
              .off{color:#e87f7f}.mut{color:#565d6d}
              code{color:#79c0ff}
            </style></head><body>
            <h1>PXcache inventory</h1>
            <div class="sub">cache state — refreshes every 10 s — loopback-only — prime host not ported (12.4)</div>
            <div id="root">loading&hellip;</div>
            <script>
            function fb(s){return (s==null||s===undefined||s==="")?"\u2014":s}
            function sz(n){if(n==null)return "\u2014";if(n>1e9)return (n/1e9).toFixed(2)+" GB";if(n>1e6)return (n/1e6).toFixed(1)+" MB";return (n/1e3).toFixed(0)+" kB"}
            function tr(xs,fn){return xs.map(fn).join("")}
            function render(d){
              var pct=d.cache.budgetBytes>0?Math.min(100,Math.round(d.cache.totalBytes*100/d.cache.budgetBytes)):0;
              document.getElementById('root').innerHTML =
                '<div>VODs <b>'+d.cache.vodCount+'</b> \u2014 <b>'+sz(d.cache.totalBytes)+'</b> of budget '+sz(d.cache.budgetBytes)+' ('+pct+'%)</div>'+
                '<div class="bar"><div class="fill" style="width:'+pct+'%"></div></div>'+
                '<div class="sub">prime host: not enabled on this 12.4 line</div>'+
                '<h2>Cached VODs (disk)</h2>'+(d.warmDisk.length?
                 '<table><tr><th>Item</th><th>Runtime</th><th>Size</th></tr>'+tr(d.warmDisk,function(r){
                  return '<tr><td>'+fb(r.name||r.itemId)+'</td><td class="c">'+Math.round(r.ticks/6e7/60)+' min</td><td class="c">'+sz(r.size)+'</td></tr>'})+'</table>'
                 :'<div class="mut">none yet</div>');
            }
            function tick(){fetch('/PXcache/Inventory').then(function(r){return r.json()}).then(render).catch(function(e){
              document.getElementById('root').textContent='inventory fetch failed: '+e})}
            tick();setInterval(tick,10000);
            </script></body></html>
            """;
    }
}
