using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using JsonObject = System.Collections.Generic.Dictionary<string, object>;

internal sealed partial class MainWindow
{
    private static readonly string[] SubtitleSources = { "SubSource", "SubDL", "OpenSubtitles" };
    private readonly Dictionary<string, SubtitleRemoteItem> subtitleTitles = new Dictionary<string, SubtitleRemoteItem>();
    private readonly Dictionary<string, SubtitleRemoteItem> subtitleFiles = new Dictionary<string, SubtitleRemoteItem>();
    private readonly CancellationTokenSource subtitleDownloadLifetime = new CancellationTokenSource();
    private CancellationTokenSource subtitleSearch;
    private bool subtitleSaving;

    private sealed class SubtitleRemoteItem
    {
        public string Provider { get; set; }
        public string Id { get; set; }
        public string Key { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    private sealed class SubtitleReply
    {
        public byte[] Bytes;
        public string FileName;
    }

    private sealed class SubtitleServiceException : Exception
    {
        public SubtitleServiceException(string message) : base(message) { }
    }

    private async Task HandleSubtitleFetch(string type, string id, JsonObject message)
    {
        if (type == "subtitle-fetch-keys" || type == "subtitle-fetch-save-key")
        {
            var result = new JsonObject { { "type", "subtitle-fetch-settings" }, { "id", id } };
            try
            {
                if (type == "subtitle-fetch-save-key")
                {
                    string provider = ResourceMessageText(message, "provider");
                    SaveSubtitleKey(provider, ResourceMessageText(message, "key").Trim());
                    result["saved"] = provider;
                }
                result["configured"] = SubtitleSources.ToDictionary(source => source, source => File.Exists(SubtitleKeyPath(source)));
            }
            catch (SubtitleServiceException error) { result["error"] = error.Message; }
            catch (Exception) { result["error"] = "无法保存字幕来源设置。"; }
            SendSubtitleReply(result);
            return;
        }
        if (type == "subtitle-fetch-download")
            await SaveOnlineSubtitle(id, ResourceMessageText(message, "key"));
        else if (type == "subtitle-fetch-search" || type == "subtitle-fetch-list")
            await SearchOnlineSubtitles(type == "subtitle-fetch-list", id, message);
    }

    private string SubtitleKeyPath(string provider)
    {
        if (Array.IndexOf(SubtitleSources, provider) < 0)
            throw new SubtitleServiceException("请选择一个字幕来源。");
        return Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "subtitle-" + provider.ToLowerInvariant() + "-key.dat");
    }

    private void SaveSubtitleKey(string provider, string key)
    {
        string path = SubtitleKeyPath(provider);
        if (key.Length == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        if (!Regex.IsMatch(key, @"\A[!-~]{1,512}\z"))
            throw new SubtitleServiceException("API Key 格式无效。");
        byte[] plain = Encoding.UTF8.GetBytes(key);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(temporary, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private string ReadSubtitleKey(string provider)
    {
        string path = SubtitleKeyPath(provider);
        if (!File.Exists(path))
            throw new SubtitleServiceException("请在设置中填写 " + provider + " API Key。");
        try
        {
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }
        catch (CryptographicException)
        {
            throw new SubtitleServiceException(provider + " 密钥无法解密，请在设置中重新保存。");
        }
    }

    private async Task SearchOnlineSubtitles(bool listTitle, string id, JsonObject message)
    {
        if (subtitleSearch != null) subtitleSearch.Cancel();
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        subtitleSearch = cancellation;
        var reply = new JsonObject { { "type", "subtitle-fetch-results" }, { "id", id } };
        try
        {
            string provider = ResourceMessageText(message, "provider");
            string key = ReadSubtitleKey(provider);
            string query = ResourceMessageText(message, "query").Trim();
            int page = SubtitlePositiveNumber(ResourceMessageText(message, "page"), 10000);
            page = Math.Max(page, 1);
            string season = ResourceMessageText(message, "season");
            if (!Regex.IsMatch(season, @"\A[0-9]{1,3}\z")) season = "";
            string language = SubtitleProviderLanguage(provider, ResourceMessageText(message, "language"));
            bool showTitles = !listTitle && provider != "OpenSubtitles";
            SubtitleRemoteItem chosen = null;
            if (listTitle)
            {
                string titleKey = ResourceMessageText(message, "key");
                if (!subtitleTitles.TryGetValue(titleKey, out chosen) || chosen.Provider != provider)
                    throw new SubtitleServiceException("请先重新搜索片名。");
            }
            else if (query.Length < 2 || query.Length > 160)
                throw new SubtitleServiceException("请输入 2 到 160 个字符的片名。");

            var rows = new List<SubtitleRemoteItem>();
            int pages = 1;
            using (HttpClient client = CreateSubtitleClient())
            {
                CancellationToken token = cancellation.Token;
                JsonObject data;
                if (provider == "SubSource")
                {
                    string path = showTitles
                        ? "/movies/search?searchType=text&q=" + Uri.EscapeDataString(query)
                        : "/subtitles?movieId=" + chosen.Id + SubtitleQuery("language", language)
                            + "&limit=30&page=" + page.ToString(CultureInfo.InvariantCulture);
                    data = await SubtitleJson(client, provider, key, HttpMethod.Get, path, null, token);
                    foreach (JsonObject item in SubtitleRows(data, "data"))
                    {
                        string name = showTitles ? SubtitleText(item, "title", "name") : SubtitleReleases(item);
                        string itemId = SubtitleText(item, showTitles ? "movieId" : "subtitleId", "id");
                        string detail = showTitles
                            ? SubtitleDetails(SubtitleText(item, "year"), SubtitleSeason(SubtitleText(item, "season")))
                            : SubtitleDetails(SubtitleLanguageLabel(SubtitleText(item, "language")), SubtitleText(item, "releaseType"), SubtitleHearingImpaired(item, "hearingImpaired"));
                        AddSubtitleRow(rows, provider, itemId, name, detail, showTitles ? "片名" : chosen.Title);
                    }
                    if (!showTitles) pages = Math.Max(1, SubtitlePositiveNumber(SubtitleText(SubtitleObject(data, "pagination"), "pages"), 10000));
                }
                else if (provider == "SubDL")
                {
                    string path = showTitles
                        ? "/movies/search?q=" + Uri.EscapeDataString(query) + "&limit=30"
                        : "/subtitles/search?sd_id=" + chosen.Id + SubtitleQuery("languages", language)
                            + SubtitleQuery("season", season) + "&unpack=0";
                    data = await SubtitleJson(client, provider, key, HttpMethod.Get, path, null, token);
                    foreach (JsonObject item in SubtitleRows(data, showTitles ? "results" : "subtitles"))
                    {
                        string itemId = SubtitleText(item, showTitles ? "sd_id" : "n_id");
                        string name = showTitles ? SubtitleText(item, "name", "original_name") : SubtitleText(item, "release_name", "name");
                        string detail = showTitles
                            ? SubtitleDetails(SubtitleText(item, "year"), SubtitleText(item, "type") == "tv" ? "剧集" : "电影")
                            : SubtitleDetails(SubtitleLanguageLabel(SubtitleText(item, "lang", "language")), SubtitleSeason(SubtitleText(item, "season")));
                        AddSubtitleRow(rows, provider, itemId, name, detail, showTitles ? "片名" : chosen.Title);
                    }
                }
                else
                {
                    string path = "/subtitles?query=" + Uri.EscapeDataString(query)
                        + SubtitleQuery("languages", language) + SubtitleQuery("season_number", season)
                        + (page > 1 ? "&page=" + page.ToString(CultureInfo.InvariantCulture) : "");
                    data = await SubtitleJson(client, provider, key, HttpMethod.Get, path, null, token);
                    foreach (JsonObject item in SubtitleRows(data, "data"))
                    {
                        JsonObject attrs = SubtitleObject(item, "attributes");
                        foreach (JsonObject file in SubtitleRows(attrs, "files"))
                        {
                            string name = SubtitleText(file, "file_name", "fileName");
                            string detail = SubtitleDetails(SubtitleLanguageLabel(SubtitleText(attrs, "language")), SubtitleText(attrs, "release"), SubtitleHearingImpaired(attrs, "hearing_impaired"));
                            AddSubtitleRow(rows, provider, SubtitleText(file, "file_id"), name, detail, query);
                        }
                    }
                    pages = Math.Max(1, SubtitlePositiveNumber(SubtitleText(data, "total_pages"), 10000));
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            var lookup = showTitles ? subtitleTitles : subtitleFiles;
            lookup.Clear();
            foreach (SubtitleRemoteItem row in rows) lookup[row.Key] = row;
            reply["items"] = rows.Select(row => new { key = row.Key, title = row.Title, detail = row.Detail }).ToArray();
            reply["titles"] = showTitles;
            reply["page"] = page;
            reply["pages"] = pages;
        }
        catch (OperationCanceledException) { reply["error"] = "字幕来源响应超时，请重试。"; }
        catch (SubtitleServiceException error) { reply["error"] = error.Message; }
        catch (Exception) { reply["error"] = "无法读取字幕来源，请检查网络或代理后重试。"; }
        finally
        {
            if (subtitleSearch == cancellation)
            {
                subtitleSearch = null;
                SendSubtitleReply(reply);
            }
            cancellation.Dispose();
        }
    }

    private async Task SaveOnlineSubtitle(string id, string fileKey)
    {
        var result = new JsonObject { { "type", "subtitle-fetch-saved" }, { "id", id } };
        if (subtitleSaving) return;
        subtitleSaving = true;
        try
        {
            SubtitleRemoteItem item;
            if (!subtitleFiles.TryGetValue(fileKey, out item))
                throw new SubtitleServiceException("字幕结果已失效，请重新搜索。");
            string provider = item.Provider;
            string key = ReadSubtitleKey(provider);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(subtitleDownloadLifetime.Token))
            using (var client = CreateSubtitleClient())
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(40));
                CancellationToken token = timeout.Token;
                SubtitleReply file;
                string name = item.Title;
                string expectedExtension = ".zip";
                if (provider == "OpenSubtitles")
                {
                    int fileId = SubtitlePositiveNumber(item.Id, int.MaxValue);
                    if (fileId == 0) throw new SubtitleServiceException("字幕文件编号无效。");
                    JsonObject data = await SubtitleJson(client, provider, key, HttpMethod.Post, "/download",
                        new { file_id = fileId, sub_format = "srt" }, token);
                    Uri link;
                    if (!Uri.TryCreate(SubtitleText(data, "link"), UriKind.Absolute, out link))
                        throw new SubtitleServiceException("OpenSubtitles 没有返回下载地址。");
                    file = await FetchSubtitle(client, provider, "", HttpMethod.Get, link, null, false, token);
                    name = SubtitleText(data, "file_name");
                    if (name.Length == 0) name = item.Title;
                    expectedExtension = ".srt";
                }
                else
                {
                    string path = "/subtitles/" + item.Id + "/download" + (provider == "SubDL" ? "?format=zip" : "");
                    file = await FetchSubtitle(client, provider, key, HttpMethod.Get, new Uri(SubtitleBase(provider) + path), null, false, token);
                }
                string extension = SubtitleFileExtension(file.Bytes, expectedExtension);
                string fileName = SafeSubtitleFileName(String.IsNullOrWhiteSpace(file.FileName) ? name : file.FileName, extension);
                token.ThrowIfCancellationRequested();
                using (var dialog = new SaveFileDialog
                {
                    Title = "保存字幕", FileName = fileName, DefaultExt = extension.TrimStart('.'),
                    Filter = extension == ".zip" ? "ZIP 字幕包 (*.zip)|*.zip" : "字幕文件 (*" + extension + ")|*" + extension,
                    AddExtension = true, OverwritePrompt = true
                })
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        File.WriteAllBytes(dialog.FileName, file.Bytes);
                        result["message"] = "已保存 " + Path.GetFileName(dialog.FileName);
                    }
                }
            }
        }
        catch (OperationCanceledException) { result["error"] = "字幕下载超时，请重试。"; }
        catch (SubtitleServiceException error) { result["error"] = error.Message; }
        catch (HttpRequestException) { result["error"] = "无法连接字幕来源，请检查网络或代理。"; }
        catch (Exception) { result["error"] = "无法保存字幕，请检查网络和保存位置。"; }
        finally
        {
            subtitleSaving = false;
            SendSubtitleReply(result);
        }
    }

    private void SendSubtitleReply(JsonObject reply)
    {
        if (!subtitleDownloadLifetime.IsCancellationRequested && !IsDisposed && !Disposing) PostBridgeMessage(reply);
    }

    private HttpClient CreateSubtitleClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        int port = LoadResourceProxyPort();
        if (port > 0) handler.Proxy = new WebProxy("127.0.0.1", port);
        return new HttpClient(handler);
    }

    private static string SubtitleBase(string provider)
    {
        if (provider == "SubSource") return "https://api.subsource.net/api/v1";
        if (provider == "SubDL") return "https://api.subdl.com/api/v2";
        return "https://api.opensubtitles.com/api/v1";
    }

    private static bool IsSubtitleHost(Uri uri, string provider)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0)
            return false;
        string domain = provider == "SubSource" ? "subsource.net" : provider == "SubDL" ? "subdl.com" : "opensubtitles.com";
        return uri.Host == domain || uri.Host.EndsWith("." + domain, StringComparison.Ordinal) ||
            (provider == "OpenSubtitles" && (uri.Host == "opensubtitles.org" || uri.Host.EndsWith(".opensubtitles.org", StringComparison.Ordinal)));
    }

    private static async Task<JsonObject> SubtitleJson(HttpClient client, string provider, string key, HttpMethod method, string path, object payload, CancellationToken token)
    {
        var reply = await FetchSubtitle(client, provider, key, method, new Uri(SubtitleBase(provider) + path), payload, true, token);
        var root = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }
            .Deserialize<JsonObject>(Encoding.UTF8.GetString(reply.Bytes).TrimStart('\uFEFF'));
        if (root == null || Object.Equals(SubtitleValue(root, "success"), false) || Object.Equals(SubtitleValue(root, "status"), false))
            throw new SubtitleServiceException(provider + " 未能处理这次请求。");
        return root;
    }

    private static async Task<SubtitleReply> FetchSubtitle(HttpClient client, string provider, string key, HttpMethod method, Uri uri, object payload, bool json, CancellationToken token)
    {
        string apiHost = new Uri(SubtitleBase(provider)).Host;
        int maximum = (json ? 4 : 25) * 1024 * 1024;
        for (int hop = 0; hop < 5; hop++)
        {
            if (!IsSubtitleHost(uri, provider)) throw new SubtitleServiceException(provider + " 返回了无法识别的下载地址。");
            using (var request = new HttpRequestMessage(method, uri))
            {
                request.Headers.UserAgent.ParseAdd("SubtitleWorkbench v1.0");
                request.Headers.Accept.ParseAdd(json ? "application/json" : "*/*");
                if (key.Length > 0 && uri.Host == apiHost)
                {
                    if (provider == "SubDL") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    else request.Headers.Add(provider == "SubSource" ? "X-API-Key" : "Api-Key", key);
                }
                if (payload != null)
                    request.Content = new StringContent(new JavaScriptSerializer().Serialize(payload), Encoding.UTF8, "application/json");
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    int status = (int)response.StatusCode;
                    if (status >= 300 && status < 400 && response.Headers.Location != null)
                    {
                        Uri next = new Uri(uri, response.Headers.Location);
                        if (json && next.Host != apiHost)
                            throw new SubtitleServiceException(provider + " 返回了异常的 API 跳转。");
                        if (status == 303 || (method == HttpMethod.Post && (status == 301 || status == 302)))
                        {
                            method = HttpMethod.Get;
                            payload = null;
                        }
                        uri = next;
                        continue;
                    }
                    if (status == 401 || status == 403) throw new SubtitleServiceException(provider + " 拒绝了请求，请确认密钥有效且有下载权限。");
                    if (status == 402 || status == 406 || status == 429) throw new SubtitleServiceException(provider + " 的请求或下载额度受限，请稍后重试。");
                    if (!response.IsSuccessStatusCode) throw new SubtitleServiceException(provider + " 请求失败（HTTP " + status + "）。");
                    if (response.Content.Headers.ContentLength > maximum)
                        throw new SubtitleServiceException("提供方返回的数据超出大小限制。");
                    using (Stream stream = await response.Content.ReadAsStreamAsync())
                    using (var buffer = new MemoryStream())
                    {
                        byte[] block = new byte[16384];
                        int count;
                        while ((count = await stream.ReadAsync(block, 0, block.Length, token)) > 0)
                        {
                            if (buffer.Length + count > maximum) throw new SubtitleServiceException("提供方返回的数据超出大小限制。");
                            buffer.Write(block, 0, count);
                        }
                        var disposition = response.Content.Headers.ContentDisposition;
                        return new SubtitleReply { Bytes = buffer.ToArray(), FileName = disposition == null ? "" : disposition.FileNameStar ?? disposition.FileName };
                    }
                }
            }
        }
        throw new SubtitleServiceException(provider + " 的下载跳转过多，请重试。");
    }

    private static string SubtitleFileExtension(byte[] data, string expected)
    {
        if (data.Length > 4 && data[0] == 0x50 && data[1] == 0x4b && data[2] == 0x03 && data[3] == 0x04) return ".zip";
        string sample = data.Length > 2 && data[0] == 0xff && data[1] == 0xfe
            ? Encoding.Unicode.GetString(data, 0, Math.Min(data.Length, 16384))
            : data.Length > 2 && data[0] == 0xfe && data[1] == 0xff
                ? Encoding.BigEndianUnicode.GetString(data, 0, Math.Min(data.Length, 16384))
                : Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 16384));
        sample = sample.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (sample.StartsWith("WEBVTT", StringComparison.Ordinal)) return ".vtt";
        if (sample.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase))
            return sample.IndexOf("[V4 Styles]", StringComparison.OrdinalIgnoreCase) >= 0 ? ".ssa" : ".ass";
        if (Regex.IsMatch(sample, @"(?m)^[ \t]*\d{1,3}:\d\d:\d\d[,.]\d{1,3}[ \t]*-->")) return ".srt";
        throw new SubtitleServiceException("提供方返回的数据无法识别为 " + expected.TrimStart('.').ToUpperInvariant() + " 字幕。");
    }

    private static string SafeSubtitleFileName(string name, string extension)
    {
        name = (name ?? "").Trim('"').Replace('\\', '/');
        name = name.Substring(name.LastIndexOf('/') + 1);
        foreach (char forbidden in Path.GetInvalidFileNameChars()) name = name.Replace(forbidden, '_');
        string suffix = Path.GetExtension(name);
        if (Regex.IsMatch(suffix, @"\A\.(zip|srt|vtt|ass|ssa)\z", RegexOptions.IgnoreCase))
            name = name.Substring(0, name.Length - suffix.Length);
        if (name.Length > 130) name = name.Substring(0, 130);
        name = name.Trim(' ', '.');
        if (String.IsNullOrEmpty(name)) name = "subtitle";
        return name + extension;
    }

    private static void AddSubtitleRow(List<SubtitleRemoteItem> entries, string provider, string id, string title, string detail, string fallback)
    {
        string pattern = provider == "SubDL" ? @"\A[A-Za-z0-9_-]{1,128}\z" : @"\A[0-9]{1,15}\z";
        if (!Regex.IsMatch(id, pattern)) return;
        title = String.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
        entries.Add(new SubtitleRemoteItem { Provider = provider, Id = id, Key = Guid.NewGuid().ToString("N"),
            Title = title.Length > 300 ? title.Substring(0, 300) : title, Detail = detail.Length > 300 ? detail.Substring(0, 300) : detail });
    }

    private static object SubtitleValue(JsonObject root, string key)
    {
        object value;
        return root != null && root.TryGetValue(key, out value) ? value : null;
    }

    private static JsonObject SubtitleObject(JsonObject root, string key) { return SubtitleValue(root, key) as JsonObject; }

    private static IEnumerable<JsonObject> SubtitleRows(JsonObject root, string key)
    {
        return (SubtitleValue(root, key) as IList ?? new object[0]).OfType<JsonObject>();
    }

    private static string SubtitleText(JsonObject root, params string[] keys)
    {
        foreach (string key in keys)
        {
            object value = SubtitleValue(root, key);
            if (value is string || value is int || value is long) return Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }
        return "";
    }

    private static string SubtitleReleases(JsonObject item)
    {
        var releases = SubtitleValue(item, "releaseInfo") as IList;
        return releases == null ? SubtitleText(item, "releaseInfo", "release")
            : String.Join(" / ", releases.OfType<string>().Where(value => !String.IsNullOrWhiteSpace(value)).Take(3));
    }

    private static string SubtitleDetails(params string[] fields) { return String.Join(" · ", fields.Where(value => !String.IsNullOrWhiteSpace(value))); }
    private static string SubtitleQuery(string key, string value) { return String.IsNullOrEmpty(value) ? "" : "&" + key + "=" + Uri.EscapeDataString(value); }
    private static string SubtitleHearingImpaired(JsonObject item, string key) { return Object.Equals(SubtitleValue(item, key), true) ? "听障字幕" : ""; }

    private static int SubtitlePositiveNumber(string value, int maximum)
    {
        int number;
        return Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && number <= maximum ? number : 0;
    }

    private static string SubtitleSeason(string value)
    {
        return Regex.IsMatch(value, @"\A[0-9]{1,3}\z") ? "第 " + value + " 季" : "";
    }

    private static readonly string[,] SubtitleLanguages =
    {
        { "en", "english", "en", "en", "英语" },
        { "zh-CN", "chinese_bg_code", "zh", "zh-cn", "简体中文" },
        { "zh-TW", "big_5_code", "zh", "zh-tw", "繁体中文" },
        { "ja", "japanese", "ja", "ja", "日语" },
        { "ko", "korean", "ko", "ko", "韩语" },
        { "es", "spanish", "es", "es", "西班牙语" },
        { "fr", "french", "fr", "fr", "法语" },
        { "de", "german", "de", "de", "德语" },
        { "pt", "portuguese", "pt", "pt", "葡萄牙语" },
        { "ru", "russian", "ru", "ru", "俄语" }
    };

    private static string SubtitleProviderLanguage(string provider, string language)
    {
        if (provider == "SubDL" && language == "zh") return "zh";
        int column = provider == "SubSource" ? 1 : provider == "SubDL" ? 2 : 3;
        for (int index = 0; index < SubtitleLanguages.GetLength(0); index++)
            if (SubtitleLanguages[index, 0] == language) return SubtitleLanguages[index, column];
        return "";
    }

    private static string SubtitleLanguageLabel(string language)
    {
        if (String.Equals(language, "zh", StringComparison.OrdinalIgnoreCase) || String.Equals(language, "Chinese", StringComparison.OrdinalIgnoreCase)) return "中文";
        for (int index = 0; index < SubtitleLanguages.GetLength(0); index++)
            for (int column = 0; column <= 3; column++)
                if (String.Equals(language, SubtitleLanguages[index, column], StringComparison.OrdinalIgnoreCase))
                    return SubtitleLanguages[index, 4];
        return language;
    }
}
