using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class TorrentDownloadJob
{
    public string Magnet { get; set; }
    public string Name { get; set; }
    public string Destination { get; set; }
    public string Gid { get; set; }
}

internal sealed partial class MainWindow
{
    private const int TorrentMetadataTimeoutSeconds = 180;
    private Process torrentProcess;
    private CancellationTokenSource torrentTransfer;
    private TorrentDownloadJob torrentJob;
    private int torrentRpcPort;
    private string torrentRpcSecret;
    private bool torrentStopRequested;
    private bool torrentClosed;
    private Dictionary<string, object> torrentDownloadStatus;
    private string torrentLogPath;

    private string TorrentJobPath
    {
        get { return Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "torrent-download.json"); }
    }

    private async Task HandleTorrentDownloadMessage(string type, Dictionary<string, object> message)
    {
        switch (type)
        {
            case "torrent-download-start":
                await ChooseTorrentDestination(ResourceMessageText(message, "sourceKey"));
                break;
            case "torrent-download-pause":
                await PauseTorrentDownload();
                break;
            case "torrent-download-resume":
                await ResumeTorrentDownload();
                break;
            case "torrent-download-stop":
            case "torrent-download-cancel":
                StopTorrentDownload();
                break;
        }
    }

    private async Task ChooseTorrentDestination(string sourceKey)
    {
        if (ResourceDownloadBlocksNewTask()) return;

        ExternalTorrent item;
        if (String.IsNullOrEmpty(sourceKey) || !externalTorrents.TryGetValue(sourceKey, out item) ||
            item == null || String.IsNullOrEmpty(item.Hash))
        {
            PostTorrentNotice("磁力信息已失效，请重新搜索后再试。");
            return;
        }

        resourceSaveDialogOpen = true;
        try
        {
            using (var picker = new FolderBrowserDialog
            {
                Description = "选择影片保存文件夹",
                ShowNewFolderButton = true,
                SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                Directory.CreateDirectory(picker.SelectedPath);
                var job = new TorrentDownloadJob
                {
                    Magnet = item.Magnet(),
                    Name = String.IsNullOrWhiteSpace(item.Title) ? "影片下载" : item.Title,
                    Destination = Path.GetFullPath(picker.SelectedPath),
                    Gid = ""
                };
                SaveTorrentJob(job);
                torrentJob = job;
            }
        }
        catch (UnauthorizedAccessException)
        {
            PostTorrentNotice("没有访问该文件夹的权限，请选择其他位置。");
            return;
        }
        catch (IOException)
        {
            PostTorrentNotice("无法写入下载记录或目标文件夹，请检查磁盘空间和权限。");
            return;
        }
        finally { resourceSaveDialogOpen = false; }
        await RunTorrentDownload();
    }

    private void RestoreTorrentDownload()
    {
        if (torrentJob != null) return;
        try
        {
            if (!File.Exists(TorrentJobPath)) return;
            var job = new JavaScriptSerializer().Deserialize<TorrentDownloadJob>(File.ReadAllText(TorrentJobPath));
            if (!IsValidTorrentJob(job)) return;
            job.Gid = "";
            torrentJob = job;
            SendTorrentJob("paused", publish: false);
        }
        catch
        {
            PostTorrentNotice("无法恢复此前的磁力下载记录。");
        }
    }

    private static bool IsValidTorrentJob(TorrentDownloadJob job)
    {
        return job != null && !String.IsNullOrWhiteSpace(job.Name) && job.Name.Length <= 400 &&
            !String.IsNullOrWhiteSpace(job.Destination) && Path.IsPathRooted(job.Destination) &&
            !String.IsNullOrWhiteSpace(job.Magnet) && job.Magnet.Length <= 8192 &&
            Regex.IsMatch(job.Magnet, @"\Amagnet:\?xt=urn:btih:(?:[a-f0-9]{40}|[a-z2-7]{32})(?:&|$)", RegexOptions.IgnoreCase);
    }

    private void SaveTorrentJob(TorrentDownloadJob job)
    {
        File.WriteAllText(TorrentJobPath, new JavaScriptSerializer().Serialize(job), Encoding.UTF8);
    }

    private async Task RunTorrentDownload()
    {
        if (torrentJob == null || torrentTransfer != null) return;
        var cancellation = new CancellationTokenSource();
        torrentTransfer = cancellation;
        torrentStopRequested = false;
        string finalState = "error";
        string errorMessage = "";
        long received = 0;
        long total = 0;
        double rate = 0;
        var metadataWait = new Stopwatch();
        var fileTaskWait = new Stopwatch();
        try
        {
            SendTorrentJob("downloading", "正在启动 BitTorrent 引擎…");
            await StartTorrentEngine(cancellation.Token);
            var options = new Dictionary<string, object>
            {
                { "dir", torrentJob.Destination },
                { "seed-time", "0" }, { "seed-ratio", "0.0" },
                { "check-integrity", "true" }, { "auto-file-renaming", "true" }
            };
            object response = await TorrentRpcAsync("aria2.addUri",
                new object[] { new[] { torrentJob.Magnet }, options }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            torrentJob.Gid = Convert.ToString(response, CultureInfo.InvariantCulture) ?? "";
            if (!Regex.IsMatch(torrentJob.Gid, @"\A[a-fA-F0-9]{8,32}\z"))
                throw new InvalidOperationException("BT 引擎没有返回有效的下载任务编号。");
            SaveTorrentJob(torrentJob);
            metadataWait.Start();

            while (true)
            {
                await Task.Delay(1000, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (torrentProcess == null || torrentProcess.HasExited)
                    throw new InvalidOperationException("BitTorrent 引擎已停止。");
                var status = await TorrentRpcAsync("aria2.tellStatus", new object[]
                {
                    torrentJob.Gid,
                    new[] { "status", "totalLength", "completedLength", "downloadSpeed", "connections", "numSeeders", "errorMessage", "followedBy", "bittorrent" }
                }, cancellation.Token) as Dictionary<string, object>;
                cancellation.Token.ThrowIfCancellationRequested();
                if (status == null) throw new InvalidOperationException("无法读取下载进度。");

                string state = TorrentField(status, "status");
                long connections = TorrentNumber(status, "connections");
                long seeders = TorrentNumber(status, "numSeeders");
                if (state == "error" || state == "removed")
                {
                    string engineError = TorrentField(status, "errorMessage");
                    errorMessage = String.IsNullOrWhiteSpace(engineError) ? "种子任务已中断，请重试。" : "下载失败：" + engineError;
                    break;
                }

                string generatedGid = TorrentFollowedByGid(status);
                if (!String.IsNullOrEmpty(generatedGid) && !String.Equals(generatedGid, torrentJob.Gid, StringComparison.OrdinalIgnoreCase))
                {
                    torrentJob.Gid = generatedGid;
                    SaveTorrentJob(torrentJob);
                    metadataWait.Restart();
                    fileTaskWait.Reset();
                    SendTorrentJob("downloading", "种子信息已取得，正在启动文件下载…");
                    continue;
                }

                // The magnet lookup can report its own byte count and completion before the file task starts.
                if (!HasTorrentFileMetadata(status))
                {
                    total = 0;
                    received = 0;
                    rate = 0;
                    if (state == "paused")
                    {
                        metadataWait.Stop();
                        SendTorrentJob("paused");
                    }
                    else if (state == "complete")
                    {
                        fileTaskWait.Start();
                        if (fileTaskWait.Elapsed >= TimeSpan.FromSeconds(15))
                        {
                            errorMessage = "磁力元数据已取得，但 aria2 未返回文件任务。诊断日志：" + torrentLogPath;
                            break;
                        }
                        SendTorrentJob("downloading", "种子信息已取得，正在启动文件下载…");
                    }
                    else
                    {
                        metadataWait.Start();
                        if (metadataWait.Elapsed >= TimeSpan.FromSeconds(TorrentMetadataTimeoutSeconds))
                        {
                            errorMessage = "3 分钟内未取得种子信息。任务记录已保留。aria2 诊断日志：" + torrentLogPath;
                            break;
                        }
                        SendTorrentJob("downloading", "获取种子信息 · " + connections.ToString(CultureInfo.InvariantCulture) +
                            " 个连接 · " + seeders.ToString(CultureInfo.InvariantCulture) + " 做种");
                    }
                    continue;
                }

                total = TorrentNumber(status, "totalLength");
                received = TorrentNumber(status, "completedLength");
                rate = TorrentNumber(status, "downloadSpeed");
                if (state == "complete")
                {
                    SendTorrentJob("verifying", "正在校验实际文件…", received, total, rate);
                    string validationError = await ValidateTorrentOutputAsync(total, received, cancellation.Token);
                    if (!String.IsNullOrEmpty(validationError))
                    {
                        errorMessage = validationError;
                        break;
                    }
                    finalState = "complete";
                    received = total;
                    break;
                }

                string note = state == "paused" ? "已暂停" :
                    connections <= 0 ? "等待节点 · " + seeders.ToString(CultureInfo.InvariantCulture) + " 做种" :
                    rate <= 0 ? "已连接 " + connections.ToString(CultureInfo.InvariantCulture) + " 个节点" : "";
                SendTorrentJob(state == "paused" ? "paused" : "downloading", note, received, total, rate);
            }
        }
        catch (OperationCanceledException)
        {
            finalState = "paused";
        }
        catch (UnauthorizedAccessException)
        {
            errorMessage = "没有保存文件的权限，请选择其他文件夹。";
        }
        catch (IOException)
        {
            errorMessage = "无法写入下载文件，请检查磁盘空间和保存位置。";
        }
        catch (Exception error)
        {
            errorMessage = String.IsNullOrWhiteSpace(error.Message) ? "下载出现错误，可以重试。" : error.Message;
        }
        finally
        {
            torrentTransfer = null;
            cancellation.Dispose();
            StopTorrentEngine();
        }

        if (torrentStopRequested)
        {
            torrentStopRequested = false;
            FinishTorrentDownload("stopped");
            return;
        }
        if (finalState == "complete")
        {
            TryForgetTorrentJob();
            FinishTorrentDownload(finalState, received, total, rate);
            return;
        }
        SendTorrentJob(finalState, errorMessage, received, total, rate);
    }

    private async Task<string> ValidateTorrentOutputAsync(long statusTotal, long statusReceived, CancellationToken cancellation)
    {
        if (statusTotal <= 0)
            return "下载器报告完成，但种子没有有效的总大小；文件未校验，任务未重置。";
        if (statusReceived < statusTotal)
            return "下载器报告完成，但已接收字节少于总大小；文件未校验，任务未重置。";

        var values = await TorrentRpcAsync("aria2.getFiles", new object[] { torrentJob.Gid }, cancellation) as IList;
        cancellation.ThrowIfCancellationRequested();
        return ValidateTorrentFiles(values, torrentJob.Destination);
    }

    private static string ValidateTorrentFiles(IList values, string destination)
    {
        if (values == null || values.Count == 0)
            return "下载器报告完成，但没有可校验的文件列表；任务未重置。";

        string root = Path.GetFullPath(destination);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? root : root + Path.DirectorySeparatorChar;
        long selectedTotal = 0;
        long selectedCompleted = 0;
        bool hasNonEmptyFile = false;

        foreach (object value in values)
        {
            var file = value as Dictionary<string, object>;
            if (file == null || !TorrentBoolean(file, "selected")) continue;

            long expected = TorrentNumber(file, "length");
            long completed = TorrentNumber(file, "completedLength");
            selectedTotal += expected;
            selectedCompleted += completed;
            if (expected <= 0) continue;
            hasNonEmptyFile = true;
            if (completed < expected)
                return "下载器报告完成，但文件分块尚未全部接收；任务未重置。";

            string filePath = TorrentField(file, "path");
            if (String.IsNullOrWhiteSpace(filePath))
                return "下载器报告完成，但文件路径缺失；任务未重置。";
            string fullPath = Path.GetFullPath(Path.IsPathRooted(filePath)
                ? filePath : Path.Combine(root, filePath));
            if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "下载器返回的文件路径超出所选目录，已阻止完成重置。";
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length < expected)
                return "下载器报告完成，但磁盘上的文件大小不足；任务未重置，请保留任务后重试。";
        }

        if (!hasNonEmptyFile || selectedTotal <= 0 || selectedCompleted < selectedTotal)
            return "所选文件没有收到完整数据；任务未重置，请保留任务后重试。";
        return "";
    }

    private static bool TorrentBoolean(Dictionary<string, object> values, string name)
    {
        object value;
        if (values == null || !values.TryGetValue(name, out value) || value == null) return false;
        if (value is bool) return (bool)value;
        return String.Equals(Convert.ToString(value, CultureInfo.InvariantCulture), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string TorrentFollowedByGid(Dictionary<string, object> status)
    {
        object value;
        if (status == null || !status.TryGetValue("followedBy", out value)) return "";
        var generated = value as IList;
        if (generated == null || generated.Count == 0 || generated[0] == null) return "";
        string gid = Convert.ToString(generated[0], CultureInfo.InvariantCulture) ?? "";
        return Regex.IsMatch(gid, @"\A[a-fA-F0-9]{8,32}\z") ? gid : "";
    }

    private static bool HasTorrentFileMetadata(Dictionary<string, object> status)
    {
        object value;
        if (status == null || !status.TryGetValue("bittorrent", out value)) return false;
        var bittorrent = value as Dictionary<string, object>;
        return bittorrent != null && bittorrent.TryGetValue("info", out value) && value is Dictionary<string, object>;
    }

    private async Task PauseTorrentDownload()
    {
        if (torrentJob == null || torrentTransfer == null || torrentStopRequested || String.IsNullOrEmpty(torrentJob.Gid)) return;
        CancellationToken token = torrentTransfer.Token;
        try
        {
            await TorrentRpcAsync("aria2.pauseAll", new object[0], token);
        }
        catch (OperationCanceledException) { }
        catch { if (!token.IsCancellationRequested) PostTorrentNotice("无法暂停当前磁力下载。"); }
    }

    private async Task ResumeTorrentDownload()
    {
        if (torrentJob == null || torrentStopRequested || resourceSaveDialogOpen || archiveTransfer != null) return;
        if (torrentTransfer == null)
        {
            await RunTorrentDownload();
            return;
        }
        if (String.IsNullOrEmpty(torrentJob.Gid)) return;
        CancellationToken token = torrentTransfer.Token;
        try
        {
            await TorrentRpcAsync("aria2.unpauseAll", new object[0], token);
        }
        catch (OperationCanceledException) { }
        catch { if (!token.IsCancellationRequested) PostTorrentNotice("无法继续当前磁力下载。"); }
    }

    private void StopTorrentDownload()
    {
        if (torrentJob == null || torrentStopRequested || resourceSaveDialogOpen) return;
        if (!TryForgetTorrentJob())
        {
            PostTorrentNotice("无法移除下载任务记录，请检查应用数据目录的权限。");
            return;
        }
        if (torrentTransfer != null)
        {
            torrentStopRequested = true;
            SendTorrentJob("stopping");
            torrentTransfer.Cancel();
            return;
        }
        StopTorrentEngine();
        FinishTorrentDownload("stopped");
    }

    private void FinishTorrentDownload(string state, long received = 0, long total = 0, double rate = 0)
    {
        ResetResourceDownloadSearch();
        torrentJob = null;
        SendTorrentJob(state, "", received, total, rate);
        torrentDownloadStatus = null;
        PublishCurrentResourceDownload();
    }

    private async Task StartTorrentEngine(CancellationToken cancellation)
    {
        if (torrentProcess != null && !torrentProcess.HasExited) return;
        int port;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally { listener.Stop(); }
        torrentRpcPort = port;
        torrentRpcSecret = Guid.NewGuid().ToString("N");
        string executable = SubtitleWorkbenchProgram.PrepareAria2();
        string aria2Directory = Path.GetDirectoryName(executable);
        string dhtPath = Path.Combine(aria2Directory, "dht.dat");
        string dhtPath6 = Path.Combine(aria2Directory, "dht6.dat");
        torrentLogPath = Path.Combine(aria2Directory, "aria2-torrent.log");
        var argumentList = new List<string>
        {
            "--no-conf=true", "--enable-rpc=true", "--rpc-listen-all=false",
            "--rpc-listen-port=" + port.ToString(CultureInfo.InvariantCulture),
            "--rpc-secret=" + torrentRpcSecret,
            "--console-log-level=warn", "--log-level=notice", "--log=\"" + torrentLogPath + "\"",
            "--summary-interval=0", "--file-allocation=none",
            "--max-concurrent-downloads=1", "--max-tries=5", "--retry-wait=3",
            "--seed-time=0", "--seed-ratio=0.0", "--bt-enable-lpd=true",
            "--enable-dht=true", "--enable-peer-exchange=true",
            "--bt-save-metadata=true", "--bt-load-saved-metadata=true",
            "--dht-file-path=\"" + dhtPath + "\"",
            "--dht-file-path6=\"" + dhtPath6 + "\"",
            "--dht-message-timeout=10", "--bt-tracker-connect-timeout=15", "--bt-tracker-timeout=20"
        };
        string arguments = String.Join(" ", argumentList);
        var start = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(executable),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        torrentProcess = Process.Start(start);
        if (torrentProcess == null) throw new InvalidOperationException("无法启动 BitTorrent 引擎。");

        for (int attempt = 0; attempt < 20; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (torrentProcess.HasExited) throw new InvalidOperationException("BitTorrent 引擎启动失败。");
            bool ready = false;
            try
            {
                await TorrentRpcAsync("aria2.getVersion", new object[0], cancellation);
                ready = true;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            if (ready) return;
            await Task.Delay(200, cancellation);
        }
        throw new InvalidOperationException("BitTorrent 引擎未能启动本地控制接口。");
    }

    private Task<object> TorrentRpcAsync(string method, object[] arguments, CancellationToken cancellation)
    {
        return Task.Run(() => TorrentRpc(method, arguments), cancellation);
    }

    private object TorrentRpc(string method, object[] arguments)
    {
        var parameters = new List<object> { "token:" + torrentRpcSecret };
        if (arguments != null) parameters.AddRange(arguments);
        var requestBody = new Dictionary<string, object>
        {
            { "jsonrpc", "2.0" }, { "id", Guid.NewGuid().ToString("N") },
            { "method", method }, { "params", parameters }
        };
        byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(requestBody));
        var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + torrentRpcPort.ToString(CultureInfo.InvariantCulture) + "/jsonrpc");
        request.Method = "POST";
        request.ContentType = "application/json";
        request.Proxy = null;
        request.Timeout = 2500;
        request.ReadWriteTimeout = 2500;
        request.ContentLength = bytes.Length;
        using (Stream output = request.GetRequestStream()) output.Write(bytes, 0, bytes.Length);
        using (var response = (HttpWebResponse)request.GetResponse())
        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
        {
            var body = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
            object error;
            if (body == null) throw new InvalidOperationException("下载引擎没有返回有效响应。");
            if (body.TryGetValue("error", out error) && error is Dictionary<string, object>)
            {
                string detail = TorrentField((Dictionary<string, object>)error, "message");
                throw new InvalidOperationException(String.IsNullOrWhiteSpace(detail) ? "下载引擎拒绝了该操作。" : detail);
            }
            object result;
            if (!body.TryGetValue("result", out result)) throw new InvalidOperationException("下载引擎没有返回操作结果。");
            return result;
        }
    }

    private static string TorrentField(Dictionary<string, object> values, string name)
    {
        object value;
        return values != null && values.TryGetValue(name, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "" : "";
    }

    private static long TorrentNumber(Dictionary<string, object> values, string name)
    {
        long number;
        return Int64.TryParse(TorrentField(values, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number : 0;
    }

    private void SendTorrentJob(string state, string statusText = "", long received = 0, long total = 0, double rate = 0, bool publish = true)
    {
        if (torrentClosed || IsDisposed || Disposing || !IsHandleCreated) return;
        Action send = () =>
        {
            if (torrentClosed || IsDisposed || Disposing) return;
            torrentDownloadStatus = new Dictionary<string, object>
            {
                { "type", "torrent-download-state" }, { "state", state },
                { "error", state == "error" ? statusText : "" },
                { "statusText", state == "error" ? "" : statusText }, { "rate", rate },
                { "name", torrentJob == null ? "" : torrentJob.Name },
                { "path", torrentJob == null ? "" : torrentJob.Destination }, { "total", total }, { "received", received }
            };
            if (publish) PostBridgeMessage(torrentDownloadStatus);
        };
        try
        {
            if (InvokeRequired) BeginInvoke(send);
            else send();
        }
        catch (InvalidOperationException) { }
    }

    private void PostTorrentNotice(string text)
    {
        if (!torrentClosed && !IsDisposed && !Disposing)
            PostBridgeMessage(new Dictionary<string, object> { { "type", "resource-notice" }, { "message", text } });
    }

    private bool TryForgetTorrentJob()
    {
        if (torrentJob == null) return true;
        try
        {
            var saved = new JavaScriptSerializer().Deserialize<TorrentDownloadJob>(File.ReadAllText(TorrentJobPath));
            if (saved != null && saved.Magnet == torrentJob.Magnet &&
                String.Equals(saved.Destination, torrentJob.Destination, StringComparison.OrdinalIgnoreCase))
                File.Delete(TorrentJobPath);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private void StopTorrentResources()
    {
        torrentClosed = true;
        if (torrentTransfer != null) torrentTransfer.Cancel();
        StopTorrentEngine();
    }

    private void StopTorrentEngine()
    {
        Process process = torrentProcess;
        if (process == null) return;
        try
        {
            if (!process.HasExited)
            {
                try { TorrentRpc("aria2.pauseAll", new object[0]); }
                catch { }
                try { TorrentRpc("aria2.forceShutdown", new object[0]); }
                catch { }
                if (!process.WaitForExit(1500) && !process.HasExited) process.Kill();
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }
        finally
        {
            process.Dispose();
            torrentProcess = null;
            torrentRpcPort = 0;
            torrentRpcSecret = null;
        }
    }
}
