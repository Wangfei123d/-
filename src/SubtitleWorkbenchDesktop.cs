using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;

[assembly: AssemblyTitle("字幕工坊")]
[assembly: AssemblyProduct("字幕工坊")]
[assembly: AssemblyDescription("SRT 双语分离、ASS 转换与台词定位工具")]

internal static class SubtitleWorkbenchProgram
{
    private static string appDataFolder;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string pathName);

    [STAThread]
    private static void Main()
    {
        appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleWorkbench");
        Directory.CreateDirectory(appDataFolder);
        ExtractResource("SubtitleWorkbench.Core.dll", "Microsoft.Web.WebView2.Core.dll");
        ExtractResource("SubtitleWorkbench.Loader.dll", "WebView2Loader.dll");
        ExtractResource("SubtitleWorkbench.Page.html", "subtitle-workbench.html");
        SetDllDirectory(appDataFolder);
        AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainWindow());
    }

    private static void ExtractResource(string resourceName, string fileName)
    {
        string outputPath = Path.Combine(appDataFolder, fileName);
        using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
        {
            if (input == null) throw new InvalidOperationException("程序资源缺失: " + resourceName);
            using (FileStream output = File.Create(outputPath)) input.CopyTo(output);
        }
    }

    private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
    {
        string assemblyPath = Path.Combine(appDataFolder, new AssemblyName(args.Name).Name + ".dll");
        return File.Exists(assemblyPath) ? Assembly.LoadFrom(assemblyPath) : null;
    }
}

internal sealed class MainWindow : Form
{
    private CoreWebView2Controller controller;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> aiRequests = new ConcurrentDictionary<string, CancellationTokenSource>();
    private static readonly HttpClient DeepSeekClient = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };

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
            string htmlPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleWorkbench", "subtitle-workbench.html");
            controller.CoreWebView2.NavigateToString(File.ReadAllText(htmlPath));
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
        if (type != "deepseek-request" || id.Length == 0) return;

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
        if (requestBody.Length > 30000)
        {
            PostAiResult(id, 0, "", "字幕上下文过长，已取消请求。请使用更具体的台词搜索。");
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
                using (HttpResponseMessage response = await DeepSeekClient.SendAsync(request, cancellation.Token))
                {
                    string body = await response.Content.ReadAsStringAsync();
                    PostAiResult(id, (int)response.StatusCode, body, "");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { PostAiResult(id, 0, "", "网络请求失败，请检查网络与 API Key 后重试。"); }
        finally
        {
            CancellationTokenSource removed;
            aiRequests.TryRemove(id, out removed);
            cancellation.Dispose();
        }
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
