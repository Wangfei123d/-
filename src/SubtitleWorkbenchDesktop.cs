using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;

[assembly: AssemblyTitle("字幕工坊")]
[assembly: AssemblyProduct("字幕工坊")]
[assembly: AssemblyDescription("SRT 双语分离、ASS 转换与台词定位工具")]

internal static class SubtitleWorkbenchProgram
{
    private static string appDataFolder;
    private static string webRuntimeFolder;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string pathName);

    [STAThread]
    private static void Main()
    {
        ServicePointManager.DefaultConnectionLimit = MainWindow.MaxTranslationConcurrency + 1;
        appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleWorkbench");
        const string coreResource = "SubtitleWorkbench.Core.dll";
        const string loaderResource = "SubtitleWorkbench.Loader.dll";
        webRuntimeFolder = Path.Combine(appDataFolder, "webview2-sdk-" + ResourceFingerprint(coreResource) + ResourceFingerprint(loaderResource));
        Directory.CreateDirectory(webRuntimeFolder);
        InstallArchiveAsset(webRuntimeFolder, "Microsoft.Web.WebView2.Core.dll", coreResource);
        InstallArchiveAsset(webRuntimeFolder, "WebView2Loader.dll", loaderResource);
        SetDllDirectory(webRuntimeFolder);
        AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainWindow());
    }

    private static string ResourceFingerprint(string resourceName)
    {
        using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
        using (var sha = SHA256.Create())
        {
            if (input == null) throw new InvalidOperationException("程序资源缺失: " + resourceName);
            return BitConverter.ToString(sha.ComputeHash(input), 0, 8).Replace("-", "");
        }
    }

    internal static string ReadEmbeddedPage()
    {
        using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream("SubtitleWorkbench.Page.html"))
        using (var reader = new StreamReader(input, Encoding.UTF8))
            return reader.ReadToEnd();
    }

    private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
    {
        string assemblyPath = Path.Combine(webRuntimeFolder, new AssemblyName(args.Name).Name + ".dll");
        return File.Exists(assemblyPath) ? Assembly.LoadFrom(assemblyPath) : null;
    }

    internal static string PrepareArchiveHttps()
    {
        string directory = Path.Combine(appDataFolder, "ArchiveHttps-8.24.0_1");
        Directory.CreateDirectory(directory);
        InstallArchiveAsset(directory, "curl.exe", "SubtitleWorkbench.ArchiveCurl.exe");
        InstallArchiveAsset(directory, "cacert.pem", "SubtitleWorkbench.ArchiveCerts.pem");
        InstallArchiveAsset(directory, "NOTICE.txt", "SubtitleWorkbench.ArchiveNotice.txt");
        return directory;
    }

    internal static string PrepareAria2()
    {
        string directory = Path.Combine(appDataFolder, "aria2-1.37.0");
        Directory.CreateDirectory(directory);
        InstallArchiveAsset(directory, "aria2c.exe", "SubtitleWorkbench.Aria2.exe");
        InstallArchiveAsset(directory, "COPYING.txt", "SubtitleWorkbench.Aria2License.txt");
        InstallArchiveAsset(directory, "LICENSE.OpenSSL.txt", "SubtitleWorkbench.Aria2OpenSSL.txt");
        InstallArchiveAsset(directory, "THIRD-PARTY-NOTICE.txt", "SubtitleWorkbench.Aria2Notice.txt");
        return Path.Combine(directory, "aria2c.exe");
    }

    private static void InstallArchiveAsset(string directory, string name, string resource)
    {
        string path = Path.Combine(directory, name);
        if (File.Exists(path)) return;
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            using (FileStream output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                if (source == null) throw new InvalidOperationException("Missing archive asset: " + resource);
                source.CopyTo(output);
            }
            try { File.Move(temporary, path); }
            catch (IOException) { if (!File.Exists(path)) throw; }
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed partial class MainWindow : Form
{
    private const int MinTranslationConcurrency = 50;
    internal const int MaxTranslationConcurrency = 2000;
    private const int DefaultTranslationConcurrency = 500;
    private CoreWebView2Controller controller;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> aiRequests = new ConcurrentDictionary<string, CancellationTokenSource>();
    private static readonly HttpClient DeepSeekClient = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly HttpClient DeepSeekPlotClient = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
    private CancellationTokenSource resourceSearch;
    private readonly CancellationTokenSource resourceCoverLifetime = new CancellationTokenSource();

    public MainWindow()
    {
        Text = "字幕工坊";
        Width = 1320;
        Height = 900;
        MinimumSize = new System.Drawing.Size(800, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = System.Drawing.Color.FromArgb(12, 17, 25);
        Shown += InitializeWebView;
        Resize += ResizeWebView;
    }

    private async void InitializeWebView(object sender, EventArgs e)
    {
        try
        {
            string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleWorkbench", "WebView2");
            Directory.CreateDirectory(userData);
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, userData, null);
            controller = await environment.CreateCoreWebView2ControllerAsync(Handle);
            controller.Bounds = ClientRectangle;
            controller.CoreWebView2.Settings.IsWebMessageEnabled = true;
            controller.CoreWebView2.WebMessageReceived += HandleWebMessage;
            controller.CoreWebView2.NewWindowRequested += HandleExternalLink;
            controller.CoreWebView2.NavigateToString(SubtitleWorkbenchProgram.ReadEmbeddedPage());
        }
        catch (Exception error)
        {
            MessageBox.Show("无法启动桌面界面。请确认已安装 Microsoft Edge WebView2 Runtime。\n\n" + error.Message, "字幕工坊", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private void ResizeWebView(object sender, EventArgs e)
    {
        if (controller != null) controller.Bounds = ClientRectangle;
    }

    private void HandleExternalLink(object sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        Uri uri;
        if (!e.IsUserInitiated || !Uri.TryCreate(e.Uri, UriKind.Absolute, out uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0) return;
        try { OpenResourceLink(uri.AbsoluteUri); }
        catch { MessageBox.Show("无法打开剧情来源链接。", "字幕工坊", MessageBoxButtons.OK, MessageBoxIcon.Information); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (resourceSearch != null) resourceSearch.Cancel();
        resourceCoverLifetime.Cancel();
        if (subtitleSearch != null) subtitleSearch.Cancel();
        subtitleDownloadLifetime.Cancel();
        StopResourceDownloads();
        base.OnFormClosed(e);
    }

    private async void HandleWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch { return; }

        JavaScriptSerializer serializer = new JavaScriptSerializer();
        Dictionary<string, object> message;
        try { message = serializer.Deserialize<Dictionary<string, object>>(raw); }
        catch { return; }

        object rawId;
        string id = message != null && message.TryGetValue("id", out rawId) ? Convert.ToString(rawId) : "";
        object rawType;
        string type = message != null && message.TryGetValue("type", out rawType) ? Convert.ToString(rawType) : "";

        if (type.StartsWith("subtitle-fetch-", StringComparison.Ordinal))
        {
            await HandleSubtitleFetch(type, id, message);
            return;
        }
        if (type == "resource-download-current")
        {
            RefreshResourceDownloadJobs();
            if (!PublishCurrentResourceDownload())
                PostBridgeMessage(new Dictionary<string, object> { { "type", "resource-download-empty" } });
            return;
        }
        if (type.StartsWith("archive-download-", StringComparison.Ordinal))
        {
            await HandleArchiveDownloadMessage(type, id, message);
            return;
        }
        if (type.StartsWith("torrent-download-", StringComparison.Ordinal))
        {
            await HandleTorrentDownloadMessage(type, message);
            return;
        }
        if (type == "resource-search")
        {
            await SearchResources(message, id);
            return;
        }
        if (type == "resource-cover")
        {
            await LoadResourceCover(ResourceMessageText(message, "identifier"), ResourceMessageText(message, "sourceKey"), id);
            return;
        }
        if (type == "resource-action")
        {
            RunResourceAction(message);
            return;
        }
        if (type == "resource-proxy-load" || type == "resource-proxy-save")
        {
            HandleResourceProxySetting(message, type == "resource-proxy-save");
            return;
        }
        if (type == "torrent-source-load" || type == "torrent-source-save")
        {
            HandleTorrentSourceSetting(type, message);
            return;
        }
        if (type == "translation-concurrency-load" || type == "translation-concurrency-save")
        {
            HandleTranslationConcurrencySetting(message, type == "translation-concurrency-save");
            return;
        }
        if (type == "deepseek-load-key")
        {
            string loadError;
            string savedKey = LoadSavedApiKey(out loadError);
            PostApiKeyLoaded(savedKey, loadError);
            return;
        }
        if (type == "deepseek-save-key")
        {
            object rawSavedKey;
            string savedKey = message.TryGetValue("apiKey", out rawSavedKey) ? Convert.ToString(rawSavedKey) : "";
            try
            {
                bool deleted = String.IsNullOrWhiteSpace(savedKey);
                SaveApiKey(savedKey);
                PostApiKeySaved(!deleted, deleted, "");
            }
            catch { PostApiKeySaved(false, false, "无法加密保存。请检查本机应用数据目录的写入权限。"); }
            return;
        }
        if (type == "deepseek-cancel")
        {
            CancellationTokenSource pending;
            if (aiRequests.TryGetValue(id, out pending)) pending.Cancel();
            return;
        }
        bool plotRequest = type == "deepseek-plot-request";
        if ((!plotRequest && type != "deepseek-request") || id.Length == 0) return;

        object rawKey;
        string apiKey = message.TryGetValue("apiKey", out rawKey) ? Convert.ToString(rawKey) : "";
        object rawPayload;
        object payload = message.TryGetValue("payload", out rawPayload) ? rawPayload : null;
        if (apiKey.Length < 8 || apiKey.Length > 512 || payload == null)
        {
            PostAiResult(id, 0, "", "API Key 或请求内容无效。");
            return;
        }

        string requestBody;
        try { requestBody = serializer.Serialize(payload); }
        catch { PostAiResult(id, 0, "", "无法准备分析请求。"); return; }
        if (requestBody.Length > (plotRequest ? 230000 : 30000))
        {
            PostAiResult(id, 0, "", "字幕上下文过长，已取消请求。请指定更具体的集数或字幕片段。");
            return;
        }

        CancellationTokenSource cancellation = new CancellationTokenSource();
        if (!aiRequests.TryAdd(id, cancellation)) { cancellation.Dispose(); return; }
        try
        {
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/chat/completions"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
                HttpClient client = plotRequest ? DeepSeekPlotClient : DeepSeekClient;
                using (HttpResponseMessage response = await client.SendAsync(request, cancellation.Token))
                {
                    string body = await response.Content.ReadAsStringAsync();
                    PostAiResult(id, (int)response.StatusCode, body, "");
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested)
                PostAiResult(id, 0, "", "DeepSeek 请求超时。请稍后重试。");
        }
        catch { PostAiResult(id, 0, "", "网络请求失败，请检查网络与 API Key 后重试。"); }
        finally
        {
            CancellationTokenSource removed;
            aiRequests.TryRemove(id, out removed);
            cancellation.Dispose();
        }
    }

    private string ResourceProxyPath
    {
        get { return Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "resource-proxy-port.txt"); }
    }

    private static bool TryReadResourceProxyPort(string text, out int port)
    {
        return int.TryParse(text, out port) && port >= 0 && port <= 65535;
    }

    private int LoadResourceProxyPort()
    {
        int port;
        return File.Exists(ResourceProxyPath) && TryReadResourceProxyPort(File.ReadAllText(ResourceProxyPath), out port) ? port : 0;
    }

    private void HandleResourceProxySetting(Dictionary<string, object> message, bool save)
    {
        var result = new Dictionary<string, object> { { "type", save ? "resource-proxy-saved" : "resource-proxy-loaded" } };
        try
        {
            if (save)
            {
                int port;
                if (!TryReadResourceProxyPort(ResourceMessageText(message, "port"), out port))
                    result["error"] = "请输入 1–65535 的端口号，或留空。";
                else
                    File.WriteAllText(ResourceProxyPath, port.ToString());
            }
            else result["port"] = LoadResourceProxyPort();
        }
        catch (IOException) { result["error"] = "无法读取或保存资源代理设置。"; }
        catch (UnauthorizedAccessException) { result["error"] = "无法读取或保存资源代理设置。"; }
        PostBridgeMessage(result);
    }

    private async Task SearchResources(Dictionary<string, object> message, string id)
    {
        if (resourceSearch != null) resourceSearch.Cancel();
        var cancellation = new CancellationTokenSource();
        resourceSearch = cancellation;
        externalTorrents.Clear();
        var result = new Dictionary<string, object> { { "type", "resource-search-result" }, { "id", id } };
        var otherSources = new List<Task>();
        int proxyPort = 0;
        try
        {
            int page;
            if (!int.TryParse(ResourceMessageText(message, "page"), out page)) page = 1;
            string query = ResourceMessageText(message, "query").Trim();
            if (query.Length > 160) query = query.Substring(0, Char.IsHighSurrogate(query[159]) ? 159 : 160);
            string url = ArchiveHttpsClient.BuildSearchUrl(query, page);
            if (url == null)
            {
                result["error"] = "请输入片名或剧名。";
            }
            else
            {
                proxyPort = LoadResourceProxyPort();
                string networkDirectory = SubtitleWorkbenchProgram.PrepareArchiveHttps();
                if (page == 1)
                {
                    otherSources.Add(SearchExternalTorrents(query, id, EmbeddedTorrentSources.Yts, networkDirectory, proxyPort, null, cancellation.Token));
                    otherSources.Add(SearchExternalTorrents(query, id, EmbeddedTorrentSources.Nyaa, networkDirectory, proxyPort, null, cancellation.Token));
                    otherSources.Add(SearchExternalTorrents(query, id, EmbeddedTorrentSources.Knaben, networkDirectory, proxyPort, null, cancellation.Token));
                    TorrentSourceConfig config = null;
                    try { config = ReadTorrentSource(); }
                    catch
                    {
                        PostBridgeMessage(new Dictionary<string, object>
                        {
                            { "type", "resource-source-result" }, { "source", "Torznab" }, { "id", id }, { "error", "无法读取来源设置" }
                        });
                    }
                    if (config != null)
                        otherSources.Add(SearchExternalTorrents(query, id, EmbeddedTorrentSources.Torznab, networkDirectory, proxyPort, config, cancellation.Token));
                }
                result["body"] = await ArchiveHttpsClient.GetJsonAsync(networkDirectory, url, proxyPort, cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            result["error"] = proxyPort > 0 ? "资源搜索超时，请检查本机代理。" : "资源搜索超时，可在设置中填写本机代理端口。";
        }
        catch (ArchiveSearchException error) { result["error"] = error.Message; }
        catch (IOException) { result["error"] = "无法读取资源代理设置或启动 HTTPS 组件。"; }
        catch (UnauthorizedAccessException) { result["error"] = "无法访问资源搜索的本机配置或组件。"; }
        catch { result["error"] = "无法启动资源搜索的 HTTPS 组件，请重试。"; }
        try
        {
            if (!cancellation.IsCancellationRequested && !IsDisposed && !Disposing) PostBridgeMessage(result);
            await Task.WhenAll(otherSources);
            if (!cancellation.IsCancellationRequested && !IsDisposed && !Disposing)
                PostBridgeMessage(new Dictionary<string, object> { { "type", "resource-search-finished" }, { "id", id } });
        }
        finally
        {
            if (resourceSearch == cancellation) resourceSearch = null;
            cancellation.Dispose();
        }
    }

    private async Task LoadResourceCover(string identifier, string sourceKey, string id)
    {
        if (resourceCoverLifetime.IsCancellationRequested) return;
        var result = new Dictionary<string, object> { { "type", "resource-cover-result" }, { "id", id } };
        try
        {
            ExternalTorrent item;
            string url = ArchiveVideoFile.IsIdentifier(identifier) ? "https://archive.org/services/img/" + identifier : "";
            if (!String.IsNullOrEmpty(sourceKey) && externalTorrents.TryGetValue(sourceKey, out item))
                url = item.CoverUrl;
            result["image"] = String.IsNullOrEmpty(url) ? "" : await ArchiveHttpsClient.GetImageAsync(
                SubtitleWorkbenchProgram.PrepareArchiveHttps(), url, LoadResourceProxyPort(), resourceCoverLifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        catch { result["image"] = ""; }
        if (!resourceCoverLifetime.IsCancellationRequested && !IsDisposed && !Disposing)
            PostBridgeMessage(result);
    }

    private void RunResourceAction(Dictionary<string, object> message)
    {
        string action = ResourceMessageText(message, "action");
        string notice = "";
        try
        {
            string sourceKey = ResourceMessageText(message, "sourceKey");
            if (!String.IsNullOrEmpty(sourceKey))
            {
                ExternalTorrent item;
                if (externalTorrents.TryGetValue(sourceKey, out item)) RunExternalTorrentAction(item, action);
            }
            else if (action == "copy" || action == "magnet")
            {
                string hash = ResourceMessageText(message, "hash");
                if (!Regex.IsMatch(hash, @"\A(?:[0-9a-fA-F]{40}|[A-Za-z2-7]{32})\z")) return;
                string title = ResourceMessageText(message, "title");
                if (title.Length > 400) title = title.Substring(0, 400);
                string magnet = "magnet:?xt=urn:btih:" + hash + "&dn=" + Uri.EscapeDataString(title) +
                    "&tr=http%3A%2F%2Fbt1.archive.org%3A6969%2Fannounce&tr=http%3A%2F%2Fbt2.archive.org%3A6969%2Fannounce";
                if (action == "copy")
                {
                    Clipboard.SetText(magnet);
                    notice = "已复制磁力链接";
                }
                else OpenResourceLink(magnet);
            }
            else if (action == "details" || action == "torrent")
            {
                string identifier = ResourceMessageText(message, "identifier");
                if (!Regex.IsMatch(identifier, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,199}\z")) return;
                string url = action == "torrent"
                    ? "https://archive.org/download/" + identifier + "/" + identifier + "_archive.torrent"
                    : "https://archive.org/details/" + identifier;
                OpenResourceLink(url);
            }
        }
        catch
        {
            if (action == "copy") notice = "无法写入剪贴板，请重试。";
            else if (action == "magnet") notice = "无法打开磁力链接，请确认已安装并关联下载客户端。";
            else notice = "无法打开资源链接。";
        }
        if (notice.Length > 0)
            PostBridgeMessage(new Dictionary<string, object> { { "type", "resource-notice" }, { "message", notice } });
    }

    private static string ResourceMessageText(Dictionary<string, object> message, string key)
    {
        object value;
        return message.TryGetValue(key, out value) ? Convert.ToString(value) ?? "" : "";
    }

    private static void OpenResourceLink(string url)
    {
        using (Process process = Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true })) { }
    }

    private void HandleTranslationConcurrencySetting(Dictionary<string, object> message, bool save)
    {
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["type"] = save ? "translation-concurrency-saved" : "translation-concurrency-loaded";
        string path = Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "translation-concurrency.txt");
        try
        {
            if (save)
            {
                object value;
                int concurrency;
                if (!message.TryGetValue("value", out value) || !int.TryParse(Convert.ToString(value), out concurrency) ||
                    concurrency < MinTranslationConcurrency || concurrency > MaxTranslationConcurrency)
                    result["error"] = "并发数必须是 50–2000 的整数。";
                else
                    File.WriteAllText(path, concurrency.ToString());
            }
            else
            {
                int concurrency;
                if (!File.Exists(path) || !int.TryParse(File.ReadAllText(path), out concurrency) ||
                    concurrency < MinTranslationConcurrency || concurrency > MaxTranslationConcurrency)
                    concurrency = DefaultTranslationConcurrency;
                result["value"] = concurrency;
            }
        }
        catch (IOException) { result["error"] = save ? "无法保存并发设置。" : "无法读取并发设置。"; }
        catch (UnauthorizedAccessException) { result["error"] = save ? "无法保存并发设置。" : "无法读取并发设置。"; }
        PostBridgeMessage(result);
    }

    private void PostAiResult(string id, int status, string body, string error)
    {
        if (controller == null || controller.CoreWebView2 == null) return;
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["type"] = "deepseek-result";
        result["id"] = id;
        result["status"] = status;
        result["body"] = body ?? "";
        result["error"] = error ?? "";
        PostBridgeMessage(result);
    }

    private string ApiKeyFilePath
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleWorkbench", "deepseek-api-key.dat"); }
    }

    private static byte[] ApiKeyEntropy
    {
        get { return Encoding.UTF8.GetBytes("SubtitleWorkbench.DeepSeek.ApiKey.v1"); }
    }

    private string LoadSavedApiKey(out string error)
    {
        error = "";
        string path = ApiKeyFilePath;
        if (!File.Exists(path)) return "";
        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            byte[] plain = ProtectedData.Unprotect(encrypted, ApiKeyEntropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }
        catch
        {
            error = "无法解密此前保存的 API Key。请重新输入并保存。";
            return "";
        }
    }

    private void SaveApiKey(string apiKey)
    {
        string path = ApiKeyFilePath;
        if (String.IsNullOrWhiteSpace(apiKey))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        if (apiKey.Length > 512) throw new InvalidOperationException("API Key 太长。");

        byte[] plain = Encoding.UTF8.GetBytes(apiKey.Trim());
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, ApiKeyEntropy, DataProtectionScope.CurrentUser); }
        finally { Array.Clear(plain, 0, plain.Length); }

        string temporaryPath = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, encrypted);
            if (File.Exists(path))
            {
                try { File.Replace(temporaryPath, path, null); }
                catch { File.Delete(path); File.Move(temporaryPath, path); }
            }
            else File.Move(temporaryPath, path);
        }
        finally
        {
            Array.Clear(encrypted, 0, encrypted.Length);
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private void PostApiKeyLoaded(string apiKey, string error)
    {
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["type"] = "deepseek-key-loaded";
        result["apiKey"] = apiKey ?? "";
        result["error"] = error ?? "";
        PostBridgeMessage(result);
    }

    private void PostApiKeySaved(bool saved, bool deleted, string error)
    {
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["type"] = "deepseek-key-saved";
        result["saved"] = saved;
        result["deleted"] = deleted;
        result["error"] = error ?? "";
        PostBridgeMessage(result);
    }

    private void PostBridgeMessage(Dictionary<string, object> result)
    {
        if (controller == null || controller.CoreWebView2 == null) return;
        try { controller.CoreWebView2.PostWebMessageAsString(new JavaScriptSerializer().Serialize(result)); }
        catch { }
    }
}

internal sealed class ArchiveSearchException : Exception
{
    public ArchiveSearchException(string message) : base(message) { }
}

internal static class ArchiveHttpsClient
{
    private const string SearchEndpoint = "https://archive.org/advancedsearch.php";

    public static string BuildSearchUrl(string query, int page)
    {
        if (query.Length > 160) query = query.Substring(0, 160);
        MatchCollection words = Regex.Matches(query, @"[\p{L}\p{M}\p{N}]+");
        if (words.Count == 0) return null;
        var terms = new List<string>();
        foreach (Match word in words) terms.Add("\"" + word.Value + "\"");
        string filter = "mediatype:movies AND format:\"Archive BitTorrent\" AND -access-restricted-item:true AND title:(" + String.Join(" AND ", terms) + ")";
        page = Math.Min(400, Math.Max(1, page));
        return SearchEndpoint + "?output=json&rows=25&page=" + page +
            "&fl%5B%5D=identifier,title,year,date,item_size,btih&q=" + Uri.EscapeDataString(filter);
    }

    public static Task<string> GetJsonAsync(string componentDirectory, string url, int proxyPort, CancellationToken cancellation)
    {
        return RunAsync(componentDirectory, url, proxyPort, cancellation, null,
            "max-time = 20", "max-filesize = 1048576");
    }

    public static async Task<string> GetThumbnailAsync(string componentDirectory, string identifier, int proxyPort, CancellationToken cancellation)
    {
        if (!ArchiveVideoFile.IsIdentifier(identifier)) return "";
        return await GetImageAsync(componentDirectory, "https://archive.org/services/img/" + identifier, proxyPort, cancellation);
    }

    public static async Task<string> GetImageAsync(string componentDirectory, string url, int proxyPort, CancellationToken cancellation)
    {
        const int maxBytes = 262144;
        string temporary = Path.Combine(Path.GetTempPath(), "SubtitleWorkbench-cover-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            await RunAsync(componentDirectory, url, proxyPort, cancellation,
                temporary, "location", "max-redirs = 4", "proto-redir = \"=https\"", "fail",
                "max-time = 12", "max-filesize = " + maxBytes);
            if (new FileInfo(temporary).Length > maxBytes) return "";
            byte[] bytes = File.ReadAllBytes(temporary);
            string mime = ThumbnailMime(bytes);
            return mime == null ? "" : "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ThumbnailMime(byte[] bytes)
    {
        if (bytes.Length < 12) return null;
        if (bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return "image/jpeg";
        if (bytes[0] == 0x89 && Encoding.ASCII.GetString(bytes, 1, 3) == "PNG") return "image/png";
        string signature = Encoding.ASCII.GetString(bytes, 0, 4);
        if (signature == "GIF8") return "image/gif";
        if (signature == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return "image/webp";
        return null;
    }

    public static async Task<string> RunAsync(string componentDirectory, string url, int proxyPort, CancellationToken cancellation, string outputPath, params string[] options)
    {
        cancellation.ThrowIfCancellationRequested();
        var configuration = new List<string>
        {
            "silent", "show-error", "globoff",
            "proto = \"=https\"",
            "tlsv1.2",
            "cacert = \"cacert.pem\"",
            "connect-timeout = 10",
            "noproxy = \"\"",
            "proxy = " + QuoteConfigValue(GetProxy(new Uri(url), proxyPort)),
            "url = " + QuoteConfigValue(url),
            "write-out = \"%{http_code}\""
        };
        configuration.AddRange(options);
        byte[] request = Encoding.UTF8.GetBytes(String.Join("\n", configuration) + "\n");
        // Windows passes command line paths in Unicode. curl's config reader uses a local text encoding.
        string arguments = "-q --config -";
        if (outputPath != null)
        {
            if (outputPath.IndexOf('"') >= 0 || outputPath.EndsWith("\\", StringComparison.Ordinal))
                throw new ArchiveSearchException("无法使用此保存路径。");
            arguments += " --output \"" + outputPath + "\"";
        }
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(componentDirectory, "curl.exe"),
            WorkingDirectory = componentDirectory,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using (Process process = Process.Start(start))
        using (cancellation.Register(() => StopRequest(process)))
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(request, 0, request.Length);
                process.StandardInput.Close();
                await Task.WhenAll(stdout, stderr);
            }
            catch (IOException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new ArchiveSearchException("无法读取资源搜索组件的响应。");
            }
            process.WaitForExit();
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new ArchiveSearchException(CurlError(process.ExitCode, proxyPort));

            string output = stdout.Result;
            int status;
            if (output.Length < 3 || !int.TryParse(output.Substring(output.Length - 3), out status))
                throw new ArchiveSearchException("无法读取资源目录的响应状态。");
            if (status < 200 || status >= 300)
                throw new ArchiveSearchException("资源目录查询失败（HTTP " + status + "）。");
            return output.Substring(0, output.Length - 3).TrimStart('\uFEFF');
        }
    }

    private static string GetProxy(Uri destination, int port)
    {
        if (port > 0) return "http://127.0.0.1:" + port;
        IWebProxy systemProxy = WebRequest.DefaultWebProxy;
        if (systemProxy == null || systemProxy.IsBypassed(destination)) return "";
        Uri proxy = systemProxy.GetProxy(destination);
        return proxy == null || proxy == destination ? "" : proxy.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    public static string QuoteConfigValue(string text)
    {
        return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
    }

    private static void StopRequest(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string CurlError(int code, int proxyPort)
    {
        switch (code)
        {
            case 5:
            case 6: return "无法解析资源目录或当前代理的地址。";
            case 7: return proxyPort > 0 ? "无法连接本机代理端口 " + proxyPort + "。" : "无法连接 Internet Archive，可在设置中填写本机代理端口。";
            case 23: return "无法写入影片，请检查剩余空间和保存位置。";
            case 28: return "网络传输超时，请重试。";
            case 33: return "文件源不接受续传，请选择一个新的保存文件名。";
            case 35: return "与 Internet Archive 建立 HTTPS 连接失败。";
            case 60:
            case 77: return "无法验证 Internet Archive 的 HTTPS 证书。";
            case 63: return "资源目录返回的数据过大，请缩小搜索范围。";
            default: return "资源目录请求失败（错误 " + code + "）。";
        }
    }
}
