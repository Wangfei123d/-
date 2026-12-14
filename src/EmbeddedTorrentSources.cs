using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;

internal sealed class TorrentSourceConfig
{
    public string Endpoint { get; set; }
    public string Key { get; set; }

    internal Uri GetEndpoint()
    {
        Uri uri;
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArchiveSearchException("请使用 HTTPS 接口地址，或本机 HTTP 地址，且不要在地址中附加密钥。");
        return uri;
    }
}

internal sealed class ExternalTorrent
{
    public string Source { get; set; }
    public string Title { get; set; }
    public string Hash { get; set; }
    public string Edition { get; set; }
    public string ReportedSize { get; set; }
    public long Size { get; set; }
    public int? Seeds { get; set; }
    public bool Raw { get; set; }
    internal List<string> Trackers { get; set; }
    internal string DetailsUrl { get; set; }
    internal string TorrentUrl { get; set; }
    internal string CoverUrl { get; set; }
    internal string Id { get { return Source + ":" + Hash; } }

    internal string Magnet()
    {
        string link = "magnet:?xt=urn:btih:" + Hash + "&dn=" + Uri.EscapeDataString(Title);
        var trackers = new List<string>();
        if (Trackers != null) trackers.AddRange(Trackers);
        trackers.AddRange(new[]
        {
            "udp://open.stealth.si:80/announce",
            "udp://tracker.opentrackr.org:1337/announce",
            "udp://tracker.torrent.eu.org:451/announce",
            "udp://open.demonii.com:1337/announce",
            "udp://open.tracker.cl:1337/announce",
            "udp://exodus.desync.com:6969/announce",
            "udp://tracker.qu.ax:6969/announce",
            "udp://tracker-udp.gbitt.info:80/announce",
            "udp://tracker.corpscorp.online:80/announce",
            "udp://tracker.startwork.cv:1337/announce",
            "udp://tracker.bittor.pw:1337/announce",
            "udp://tracker2.dler.org:80/announce",
            "http://tracker.dler.org:6969/announce",
            "http://tracker.dler.com:6969/announce",
            "udp://explodie.org:6969/announce",
            "udp://tracker.tryhackx.org:6969/announce",
            "udp://tracker.t-rb.org:6969/announce",
            "udp://tracker.ixuexi.click:6969/announce",
            "udp://tracker.edkj.club:6969/announce",
            "https://tracker.aburaya.live:443/announce"
        });
        if (Source == EmbeddedTorrentSources.Nyaa) trackers.Add("http://nyaa.tracker.wf:7777/announce");
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string tracker in trackers)
        {
            if (String.IsNullOrWhiteSpace(tracker) || added.Count >= 20 || !added.Add(tracker)) continue;
            link += "&tr=" + Uri.EscapeDataString(tracker);
        }
        return link;
    }
}

internal static class EmbeddedTorrentSources
{
    internal const string Yts = "YTS";
    internal const string Nyaa = "Nyaa Raw";
    internal const string Knaben = "Knaben";
    internal const string Torznab = "Torznab";
    private const string NyaaNamespace = "https://nyaa.si/xmlns/nyaa";
    private const int MaxResults = 25;
    private static readonly Regex HardSub = new Regex(
        @"(?:\b(?:hard[ ._-]*subs?|hardsubbed|hardcoded)\b|(?:^|[\s._\[(])HC(?:$|[\s._\])])|硬字幕|内嵌硬字幕)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static async Task<List<ExternalTorrent>> SearchAsync(string componentDirectory, string source,
        string query, int port, TorrentSourceConfig config, CancellationToken cancellation)
    {
        string encoded = Uri.EscapeDataString(query);
        string url;
        var options = new List<string> { "max-time = 12", "max-filesize = 1048576" };
        if (source == Yts)
            url = "https://movies-api.accel.li/api/v2/list_movies.json?limit=15&query_term=" + encoded;
        else if (source == Nyaa)
            url = "https://nyaa.si/?page=rss&c=1_4&q=" + encoded;
        else if (source == Knaben)
        {
            url = "https://api.knaben.org/v1";
            var body = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "search_type", "75%" }, { "search_field", "title" }, { "query", query },
                { "order_by", "seeders" }, { "order_direction", "desc" },
                { "categories", new[] { 3000000, 2000000 } }, { "from", 0 }, { "size", MaxResults },
                { "hide_unsafe", true }, { "hide_xxx", true }
            });
            options.Add("request = \"POST\"");
            options.Add("header = \"Content-Type: application/json\"");
            options.Add("data-raw = " + ArchiveHttpsClient.QuoteConfigValue(body));
        }
        else if (source == Torznab && config != null)
            url = config.GetEndpoint().AbsoluteUri + "?t=search&limit=25&q=" + encoded + "&apikey=" + Uri.EscapeDataString(config.Key ?? "");
        else
            return new List<ExternalTorrent>();

        if (source == Torznab && config.GetEndpoint().IsLoopback)
        {
            options.Add("proto = \"=http,https\"");
            options.Add("proxy = \"\"");
        }
        string response = await ArchiveHttpsClient.RunAsync(componentDirectory, url, port, cancellation, null, options.ToArray());
        if (source == Yts) return ParseYts(response);
        if (source == Knaben) return ParseKnaben(response);
        return ParseFeed(response, source);
    }

    private static List<ExternalTorrent> ParseYts(string json)
    {
        var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        var data = Value(root, "data") as Dictionary<string, object>;
        if (Text(root, "status") != "ok" || data == null) throw new ArchiveSearchException("YTS 返回了无法读取的结果。");
        var results = new List<ExternalTorrent>();
        foreach (object entry in (Value(data, "movies") as IList ?? new object[0]))
        {
            var movie = entry as Dictionary<string, object>;
            string title = Text(movie, "title");
            if (String.IsNullOrWhiteSpace(title) || HardSub.IsMatch(title)) continue;
            string year = Text(movie, "year");
            foreach (object version in (Value(movie, "torrents") as IList ?? new object[0]))
            {
                var release = version as Dictionary<string, object>;
                string hash = GetHash(Text(release, "hash"));
                if (hash == null) continue;
                results.Add(new ExternalTorrent
                {
                    Source = Yts,
                    Title = Shorten(title + (Regex.IsMatch(year, @"^\d{4}$") ? " (" + year + ")" : "")),
                    Hash = hash,
                    Edition = Shorten((Text(release, "quality") + " " + Text(release, "type")).Trim()),
                    Size = Number(Text(release, "size_bytes")),
                    Seeds = SeedCount(Text(release, "seeds")),
                    DetailsUrl = SafeUrl(Text(movie, "url"), Yts, "/movies/"),
                    TorrentUrl = SafeUrl(Text(release, "url"), Yts, "/torrent/download/"),
                    CoverUrl = SafeUrl(Text(movie, "medium_cover_image"), Yts, "/assets/images/")
                });
                if (results.Count >= MaxResults) return results;
            }
        }
        return results;
    }

    private static List<ExternalTorrent> ParseKnaben(string json)
    {
        var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        var results = new List<ExternalTorrent>();
        foreach (object entry in (Value(root, "hits") as IList ?? new object[0]))
        {
            var hit = entry as Dictionary<string, object>;
            if (hit == null) continue;
            string title = Text(hit, "title");
            if (String.IsNullOrWhiteSpace(title) || HardSub.IsMatch(title)) continue;
            string hash = GetHash(Text(hit, "hash"));
            if (hash == null) continue;
            string origin = Text(hit, "cachedOrigin");
            if (String.IsNullOrWhiteSpace(origin)) origin = Text(hit, "tracker");
            results.Add(new ExternalTorrent
            {
                Source = Knaben,
                Title = Shorten(title),
                Hash = hash,
                Edition = Shorten(origin),
                Size = Number(Text(hit, "bytes")),
                Seeds = SeedCount(Text(hit, "seeders")),
                Trackers = ReadTrackers(Text(hit, "magnetUrl"), hash),
                DetailsUrl = SafeUrl(Text(hit, "details"), Knaben, "/")
            });
            if (results.Count >= MaxResults) break;
        }
        return results;
    }

    private static List<ExternalTorrent> ParseFeed(string xml, string source)
    {
        var document = new XmlDocument { XmlResolver = null };
        using (var body = new StringReader(xml))
        using (var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            document.Load(reader);
        XmlNode channel = document.SelectSingleNode("/rss/channel");
        if (channel == null) throw new ArchiveSearchException("资源来源没有返回可读的种子列表。");

        var results = new List<ExternalTorrent>();
        foreach (XmlNode item in channel.SelectNodes("item"))
        {
            string title = Child(item, "title");
            if (String.IsNullOrWhiteSpace(title) || HardSub.IsMatch(title)) continue;
            string link = Child(item, "link");
            string magnet = TorznabAttribute(item, "magneturl");
            if (String.IsNullOrWhiteSpace(magnet) && link.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) magnet = link;
            string hash = source == Nyaa ? GetHash(Child(item, "infoHash", NyaaNamespace))
                : GetHash(TorznabAttribute(item, "infohash")) ?? MagnetHash(magnet) ?? MagnetHash(link);
            if (hash == null) continue;
            results.Add(new ExternalTorrent
            {
                Source = source,
                Title = Shorten(title),
                Hash = hash,
                Raw = source == Nyaa,
                Size = Number(TorznabAttribute(item, "size")),
                ReportedSize = source == Nyaa ? Shorten(Child(item, "size", NyaaNamespace)) : "",
                Seeds = SeedCount(source == Nyaa ? Child(item, "seeders", NyaaNamespace) : TorznabAttribute(item, "seeders")),
                Trackers = ReadTrackers(magnet, hash),
                DetailsUrl = source == Nyaa ? SafeUrl(Child(item, "guid"), Nyaa, "/view/") : "",
                TorrentUrl = source == Nyaa ? SafeUrl(link, Nyaa, "/download/") : ""
            });
            if (results.Count >= MaxResults) break;
        }
        return results;
    }

    private static string TorznabAttribute(XmlNode item, string name)
    {
        foreach (XmlNode child in item.ChildNodes)
        {
            if (child.LocalName != "attr" || child.Attributes == null) continue;
            var field = child.Attributes["name"];
            var value = child.Attributes["value"];
            if (field != null && value != null && String.Equals(field.Value, name, StringComparison.OrdinalIgnoreCase))
                return value.Value;
        }
        return "";
    }

    private static string Child(XmlNode node, string name, string ns = "")
    {
        foreach (XmlNode child in node.ChildNodes)
            if (child.LocalName == name && child.NamespaceURI == ns) return child.InnerText.Trim();
        return "";
    }

    private static string MagnetHash(string text)
    {
        if (!text.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return null;
        Match match = Regex.Match(text, @"(?:[?&])xt=urn(?::|%3A)btih(?::|%3A)([a-z0-9]+)(?:&|$)", RegexOptions.IgnoreCase);
        return match.Success ? GetHash(match.Groups[1].Value) : null;
    }

    private static List<string> ReadTrackers(string magnet, string expectedHash)
    {
        var trackers = new List<string>();
        if (String.IsNullOrWhiteSpace(magnet) || magnet.Length > 8192 ||
            !String.Equals(MagnetHash(magnet), expectedHash, StringComparison.OrdinalIgnoreCase)) return trackers;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(magnet, @"(?:\?|&)tr=([^&]+)", RegexOptions.IgnoreCase))
        {
            if (trackers.Count >= 10) break;
            string tracker;
            try { tracker = Uri.UnescapeDataString(match.Groups[1].Value.Replace("+", "%20")); }
            catch { continue; }
            Uri uri;
            if (!Uri.TryCreate(tracker, UriKind.Absolute, out uri) ||
                (uri.Scheme != "udp" && uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.UserInfo.Length != 0 || uri.IsLoopback || uri.Fragment.Length != 0 ||
                uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(uri.AbsoluteUri)) trackers.Add(uri.AbsoluteUri);
        }
        return trackers;
    }

    private static string GetHash(string value)
    {
        return Regex.IsMatch(value, @"\A(?:[a-fA-F0-9]{40}|[a-zA-Z2-7]{32})\z") ? value.ToLowerInvariant() : null;
    }

    private static string SafeUrl(string text, string source, string prefix)
    {
        Uri url;
        if (!Uri.TryCreate(text, UriKind.Absolute, out url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length > 0 || !url.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            return "";
        if (source == Nyaa && url.Host == "nyaa.si") return url.AbsoluteUri;
        if (source == Yts && (url.Host == "yts.pw" || url.Host == "yts.sorip.info" || url.Host == "movies-api.accel.li"))
            return url.AbsoluteUri;
        if (source == Knaben && (url.Host == "knaben.org" || url.Host == "knaben.xyz")) return url.AbsoluteUri;
        return "";
    }

    private static object Value(Dictionary<string, object> data, string name)
    {
        object value;
        return data != null && data.TryGetValue(name, out value) ? value : null;
    }

    private static string Text(Dictionary<string, object> data, string name)
    {
        return Convert.ToString(Value(data, name), CultureInfo.InvariantCulture) ?? "";
    }

    private static long Number(string value)
    {
        long parsed;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
    }

    private static int? SeedCount(string value)
    {
        int parsed;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) ? parsed : (int?)null;
    }

    private static string Shorten(string text)
    {
        return text.Length <= 300 ? text : text.Substring(0, Char.IsHighSurrogate(text[299]) ? 299 : 300);
    }
}

internal sealed partial class MainWindow
{
    private readonly Dictionary<string, ExternalTorrent> externalTorrents = new Dictionary<string, ExternalTorrent>();

    private string TorrentSourceSettingsPath
    {
        get { return Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "torrent-source.dat"); }
    }

    private TorrentSourceConfig ReadTorrentSource()
    {
        if (!File.Exists(TorrentSourceSettingsPath)) return null;
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(TorrentSourceSettingsPath), null, DataProtectionScope.CurrentUser);
        try
        {
            return new JavaScriptSerializer().Deserialize<TorrentSourceConfig>(Encoding.UTF8.GetString(bytes));
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    private void HandleTorrentSourceSetting(string type, Dictionary<string, object> message)
    {
        bool save = type == "torrent-source-save";
        var result = new Dictionary<string, object> { { "type", save ? "torrent-source-saved" : "torrent-source-loaded" } };
        try
        {
            if (save)
            {
                var config = new TorrentSourceConfig
                {
                    Endpoint = ResourceMessageText(message, "endpoint").Trim(),
                    Key = ResourceMessageText(message, "key").Trim()
                };
                if (config.Endpoint.Length == 0 && config.Key.Length == 0)
                {
                    File.Delete(TorrentSourceSettingsPath);
                }
                else
                {
                    if (config.Endpoint.Length > 500 || config.Key.Length > 512)
                        throw new ArchiveSearchException("接口地址或 API Key 过长。");
                    config.GetEndpoint();
                    byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(config));
                    string path = TorrentSourceSettingsPath;
                    string pending = path + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        byte[] encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllBytes(pending, encrypted);
                        if (File.Exists(path)) File.Replace(pending, path, null);
                        else File.Move(pending, path);
                    }
                    finally
                    {
                        Array.Clear(bytes, 0, bytes.Length);
                        File.Delete(pending);
                    }
                }
            }
            else
            {
                TorrentSourceConfig config = ReadTorrentSource();
                result["endpoint"] = config == null ? "" : config.Endpoint;
                result["key"] = config == null ? "" : config.Key;
            }
        }
        catch (ArchiveSearchException error) { result["error"] = error.Message; }
        catch { result["error"] = "无法读取或保存影片来源设置。"; }
        PostBridgeMessage(result);
    }

    private async Task SearchExternalTorrents(string query, string id, string source, string directory, int proxyPort,
        TorrentSourceConfig config, CancellationToken cancellation)
    {
        var result = new Dictionary<string, object> { { "type", "resource-source-result" }, { "id", id }, { "source", source } };
        try
        {
            var items = await EmbeddedTorrentSources.SearchAsync(directory, source, query, proxyPort, config, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var rows = new List<object>();
            foreach (ExternalTorrent item in items)
            {
                if (externalTorrents.ContainsKey(item.Id)) continue;
                externalTorrents.Add(item.Id, item);
                rows.Add(new
                {
                    key = item.Id, title = item.Title, hash = item.Hash, source = item.Source, edition = item.Edition,
                    size = item.Size, reportedSize = item.ReportedSize, seeds = item.Seeds, raw = item.Raw,
                    hasDetails = !String.IsNullOrEmpty(item.DetailsUrl), hasTorrent = !String.IsNullOrEmpty(item.TorrentUrl),
                    hasCover = !String.IsNullOrEmpty(item.CoverUrl)
                });
            }
            result["items"] = rows;
        }
        catch (OperationCanceledException) { return; }
        catch { result["error"] = "来源暂不可用"; }
        if (!cancellation.IsCancellationRequested && !IsDisposed && !Disposing) PostBridgeMessage(result);
    }

    private void RunExternalTorrentAction(ExternalTorrent item, string action)
    {
        if (action == "copy")
        {
            System.Windows.Forms.Clipboard.SetText(item.Magnet());
            PostArchiveNotice("已复制磁力链接");
        }
        else if (action == "magnet") OpenResourceLink(item.Magnet());
        else if (action == "details" && !String.IsNullOrEmpty(item.DetailsUrl)) OpenResourceLink(item.DetailsUrl);
        else if (action == "torrent" && !String.IsNullOrEmpty(item.TorrentUrl)) OpenResourceLink(item.TorrentUrl);
    }
}
