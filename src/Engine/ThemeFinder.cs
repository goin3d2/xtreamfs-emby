using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace XtreamFS.Engine
{
    /// <summary>
    /// Finds TV theme songs for shows and writes them as theme.mp3 in the .strm folder.
    /// Same rules and themes.json format as the Docker version: themes come from Plex's theme
    /// server (one MP3 per TVDB series id), each show's TVDB id is looked up on TMDB once, a
    /// found theme isn't asked about again, a show with no theme (or no TVDB id) is asked again
    /// after the retry period, and each refresh looks up at most <see cref="Limit"/> shows.
    /// </summary>
    public sealed class ThemeFinder
    {
        const string Plex = "http://tvthemes.plexapp.com/{0}.mp3";
        const string Tmdb = "https://api.themoviedb.org/3/tv/{0}/external_ids";
        const int MinBytes = 16 * 1024, MaxBytes = 25 * 1024 * 1024;
        const long FailedRetry = 12 * 3600;

        static readonly HttpClient Http = CreateClient();
        static HttpClient CreateClient()
        {
            var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            h.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "xtreamfs");
            return h;
        }

        readonly string _path;
        readonly LogRing _log;
        readonly object _lock = new object();
        public string Key;
        public int Limit;
        public long Retry;
        public Dictionary<string, object> State;   // TMDB id -> {"v": TVDB id, "s": status, "t": checked}
        public Dictionary<string, object> Last = new Dictionary<string, object>();

        public ThemeFinder(string dataDir, LogRing log, string key, int limit, double retryDays)
        {
            _path = Path.Combine(dataDir, "themes.json");
            _log = log;
            Key = (key ?? "").Trim();
            Limit = Math.Max(0, limit);
            Retry = (long)(Math.Max(1.0, retryDays) * 86400);
            State = Store.ReadJson(_path) as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (Key.Length == 0)
                _log.Warn("Themes: theme songs are on but the TMDB API key is empty; no TVDB ids can be found, so no new themes will be added");
        }

        public void Save() { lock (_lock) Store.WriteJson(_path, State); }

        static Dictionary<string, object> Entry(Dictionary<string, object> state, string tmdb) =>
            tmdb.Length > 0 ? Json.Get(state, tmdb) as Dictionary<string, object> : null;

        bool Due(Dictionary<string, object> st, long now)
        {
            if (st == null) return true;
            var age = now - Naming.ToInt(Json.Get(st, "t"));
            var s = Json.S(Json.Get(st, "s"));
            if (s == "found") return false;
            if (s == "error") return age >= FailedRetry;
            return age >= Retry; // "none" or "noid"
        }

        /// <summary>Keep themes already on disk and list shows to fetch (up to the limit).
        /// Fills in <paramref name="want"/> for kept files so the sync doesn't delete them.</summary>
        public List<(string rel, string tmdb, long mtime)> Plan(
            List<(string dir, string tmdb, long mtime)> shows, Dictionary<string, string> old,
            Dictionary<string, string> want, Func<string, string> full)
        {
            var now = Naming.Now();
            var jobs = new List<(string, string, long)>();
            int lookups = 0;
            foreach (var (dir, tmdb, mtime) in shows)
            {
                var rel = dir + "/theme.mp3";
                var st = Entry(State, tmdb);
                old.TryGetValue(rel, out var had);
                var have = (had ?? "").StartsWith("theme:", StringComparison.Ordinal) && File.Exists(full(rel));
                if (have && st != null && Json.S(Json.Get(st, "s")) == "found" && had == "theme:" + Json.S(Json.Get(st, "v")))
                {
                    want[rel] = had;
                    continue;
                }
                if (have) want[rel] = had; // keep it until a replacement is downloaded
                if (tmdb.Length == 0 || !Naming.IsDigits(tmdb)) continue;
                if (st != null && Json.S(Json.Get(st, "s")) == "found" && Json.Truthy(Json.Get(st, "v")))
                {
                    jobs.Add((rel, tmdb, mtime)); // known theme, file missing: just download it
                    continue;
                }
                if (Key.Length == 0 && !(st != null && Json.Truthy(Json.Get(st, "v")))) continue;
                if (lookups < Limit && Due(st, now))
                {
                    lookups++;
                    jobs.Add((rel, tmdb, mtime));
                }
            }
            return jobs;
        }

        sealed class TmdbRejected : Exception { public TmdbRejected() : base("TMDB rejected the API key (HTTP 401)") { } }

        async Task<string> TvdbOf(string tmdb, CancellationToken ct)
        {
            var url = string.Format(Tmdb, tmdb);
            var v4 = Key.Length > 40; // a v4 read access token
            if (!v4) url += "?api_key=" + Uri.EscapeDataString(Key);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (v4) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Key);
                    using (var r = await Http.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        var code = (int)r.StatusCode;
                        if (code == 429) { await Task.Delay(2000 * (attempt + 1), ct).ConfigureAwait(false); continue; }
                        if (code == 404) return null;
                        if (code == 401) throw new TmdbRejected();
                        r.EnsureSuccessStatusCode();
                        var v = Json.Get(Json.Parse(await r.Content.ReadAsStringAsync().ConfigureAwait(false)), "tvdb_id");
                        return Json.Truthy(v) ? Json.S(v) : null;
                    }
                }
            }
            throw new IOException("TMDB rate limit");
        }

        public static bool IsMp3(byte[] d)
        {
            if (d == null || d.Length < MinBytes || d.Length > MaxBytes) return false;
            if (d[0] == (byte)'I' && d[1] == (byte)'D' && d[2] == (byte)'3') return true;
            var b1 = d[1];
            return d[0] == 0xFF && (b1 & 0xE0) == 0xE0 && (b1 & 0x18) != 0x08 && (b1 & 0x06) != 0;
        }

        /// <summary>Look up and download themes for <paramref name="jobs"/>. Returns how many were written.</summary>
        public async Task<long> Fetch(List<(string rel, string tmdb, long mtime)> jobs, Dictionary<string, string> want,
                                      Func<string, string> full, Action saveManifest, Action<long, long> progress,
                                      CancellationToken ct)
        {
            var t0 = DateTime.UtcNow;
            long found = 0, none = 0, noid = 0, error = 0;
            var tmdbOk = Key.Length > 0;
            _log.Info($"Themes: checking {jobs.Count} shows");
            int i = 0;
            try
            {
                foreach (var (rel, tmdb, mtime) in jobs)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    var st = new Dictionary<string, object>(Entry(State, tmdb) ?? new Dictionary<string, object>());
                    try
                    {
                        var tvdb = Json.S(Json.Get(st, "v"));
                        if (tvdb.Length == 0)
                        {
                            if (!tmdbOk) continue;
                            tvdb = await TvdbOf(tmdb, ct).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(tvdb)) { st["s"] = "noid"; st["t"] = Naming.Now(); noid++; continue; }
                            st["v"] = tvdb;
                        }
                        using (var r = await Http.GetAsync(string.Format(Plex, tvdb), ct).ConfigureAwait(false))
                        {
                            var code = (int)r.StatusCode;
                            if (code == 404 || code == 410) { st["s"] = "none"; st["t"] = Naming.Now(); none++; continue; }
                            var data = code == 200 ? await r.Content.ReadAsByteArrayAsync().ConfigureAwait(false) : null;
                            if (code != 200 || !IsMp3(data)) { st["s"] = "error"; st["t"] = Naming.Now(); error++; continue; }
                            var path = full(rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            var tmp = path + ".tmp";
                            File.WriteAllBytes(tmp, data);
                            File.SetLastWriteTimeUtc(tmp, DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime);
                            if (File.Exists(path)) File.Delete(path);
                            File.Move(tmp, path);
                            want[rel] = "theme:" + tvdb;
                            st["s"] = "found"; st["t"] = Naming.Now();
                            found++;
                        }
                    }
                    catch (TmdbRejected e)
                    {
                        _log.Error($"Themes: {e.Message}; skipping TMDB lookups this refresh");
                        tmdbOk = false;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception e)
                    {
                        _log.Debug($"Themes: {rel}: {e.Message}");
                        st["s"] = "error"; st["t"] = Naming.Now();
                        error++;
                    }
                    finally
                    {
                        if (st.Count > 0) lock (_lock) State[tmdb] = st;
                        progress?.Invoke(i, jobs.Count);
                        if (i % 100 == 0 || i == jobs.Count) { Save(); saveManifest(); }
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                Save();
                saveManifest();
                Last = new Dictionary<string, object>
                {
                    ["found"] = found, ["none"] = none, ["noid"] = noid, ["error"] = error,
                    ["time"] = Naming.Now(), ["checked"] = (long)jobs.Count,
                };
                _log.Info($"Themes: {found} saved, {none} not on Plex, {noid} without a TVDB id, {error} failed in {(long)(DateTime.UtcNow - t0).TotalSeconds}s");
            }
            return found;
        }

        public Dictionary<string, object> Summary()
        {
            lock (_lock)
            {
                var c = State.Values.Select(v => Json.S(Json.Get(v, "s"))).GroupBy(s => s).ToDictionary(g => g.Key, g => (long)g.Count());
                long N(string k) => c.TryGetValue(k, out var n) ? n : 0;
                return new Dictionary<string, object>
                {
                    ["found"] = N("found"), ["none"] = N("none"), ["noid"] = N("noid"), ["error"] = N("error"),
                    ["known"] = (long)State.Count, ["last"] = Last,
                };
            }
        }
    }
}
