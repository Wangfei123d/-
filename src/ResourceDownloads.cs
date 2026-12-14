using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class ArchiveVideoFile
{
    public string Identifier { get; set; }
    public string Name { get; set; }
    public long Size { get; set; }
    public string Sha1 { get; set; }
    public bool Original { get; set; }

    internal static bool IsIdentifier(string text)
    {
        return !String.IsNullOrEmpty(text) && Regex.IsMatch(text, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,199}\z");
    }

    internal static bool IsVideoPath(string name)
    {
        if (String.IsNullOrWhiteSpace(name) || name.Length > 800 ||
            !Regex.IsMatch(name, @"\.(?:mp4|m4v|mkv|webm|mov|avi|mpg|mpeg|ts|m2ts|wmv|ogv|flv|vob|rmvb|3gp|mxf)\z", RegexOptions.IgnoreCase))
            return false;
        foreach (char character in name)
            if (Char.IsControl(character) || character == '\\') return false;
        foreach (string segment in name.Split('/'))
            if (segment.Length == 0 || segment == "." || segment == "..") return false;
        return true;
    }

    internal bool IsValid()
    {
        return IsIdentifier(Identifier) && IsVideoPath(Name) && Size > 0 &&
            (String.IsNullOrEmpty(Sha1) || Regex.IsMatch(Sha1, @"\A[a-fA-F0-9]{40}\z"));
    }

    internal string DownloadUrl()
    {
        var segments = Array.ConvertAll(Name.Split('/'), Uri.EscapeDataString);
        return "https://archive.org/download/" + Identifier + "/" + String.Join("/", segments);
    }

    internal string SuggestedName()
    {
        string name = Name.Substring(Name.LastIndexOf('/') + 1);
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        name = name.Trim(' ', '.');
        return name.Length == 0 || name.Length > 200 ? "video" + Path.GetExtension(name) : name;
    }

    internal static List<ArchiveVideoFile> ReadList(string json, string identifier)
    {
        var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        object entries;
        if (data == null || !data.TryGetValue("result", out entries) || !(entries is IList))
            throw new ArchiveSearchException("资源目录没有返回可读的文件列表。");

        var files = new List<ArchiveVideoFile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (object entry in (IList)entries)
        {
            var fields = entry as Dictionary<string, object>;
            if (fields == null) continue;
            string visibility = ReadField(fields, "private");
            if (String.Equals(visibility, "true", StringComparison.OrdinalIgnoreCase) ||
                visibility == "1" || String.Equals(visibility, "yes", StringComparison.OrdinalIgnoreCase))
                continue;
            long size;
            if (!long.TryParse(ReadField(fields, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out size))
                continue;
            string digest = ReadField(fields, "sha1");
            var file = new ArchiveVideoFile
            {
                Identifier = identifier,
                Name = ReadField(fields, "name"),
                Size = size,
                Sha1 = Regex.IsMatch(digest, @"\A[0-9A-Fa-f]{40}\z") ? digest.ToLowerInvariant() : "",
                Original = ReadField(fields, "source") == "original"
            };
            if (file.IsValid() && names.Add(file.Name)) files.Add(file);
        }
        files.Sort((left, right) =>
        {
            int sourceOrder = right.Original.CompareTo(left.Original);
            return sourceOrder == 0 ? StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name) : sourceOrder;
        });
        return files;
    }

    private static string ReadField(Dictionary<string, object> fields, string name)
    {
        object value;
        return fields.TryGetValue(name, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "" : "";
    }
}

internal sealed class ArchiveDownloadJob
{
    public ArchiveVideoFile Video { get; set; }
    public string Destination { get; set; }
    internal string PartialPath { get { return Destination + ".subtitleworkbench.part"; } }
    internal string MarkerPath { get { return PartialPath + ".json"; } }

    private string SourceMarker()
    {
        return new JavaScriptSerializer().Serialize(new { Video.Identifier, Video.Name, Video.Size, Video.Sha1 });
    }

    internal long BytesOnDisk()
    {
        var info = new FileInfo(PartialPath);
        return info.Exists ? info.Length : 0;
    }

    internal void CheckDestination()
    {
        if (File.Exists(Destination))
            throw new ArchiveSearchException("保存位置已有文件，请选择其他文件名。");
        if (File.Exists(MarkerPath))
        {
            if (!String.Equals(File.ReadAllText(MarkerPath), SourceMarker(), StringComparison.Ordinal))
                throw new ArchiveSearchException("该位置有其他影片的未完成文件，请选择其他文件名。");
        }
        else
        {
            if (File.Exists(PartialPath))
                throw new ArchiveSearchException("该位置有未关联的临时文件，请选择其他文件名。");
            using (var marker = new FileStream(MarkerPath, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(marker))
                writer.Write(SourceMarker());
        }
    }

    internal async Task DownloadAsync(string componentDirectory, int port, CancellationToken cancellation, Action verifyStarted)
    {
        CheckDestination();
        using (var taskLock = new FileStream(MarkerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            long alreadyWritten = BytesOnDisk();
            if (alreadyWritten > Video.Size)
                throw new ArchiveSearchException("未完成文件大小异常，请选择一个新的保存文件名。");
            if (alreadyWritten < Video.Size)
            {
                await ArchiveHttpsClient.RunAsync(componentDirectory, Video.DownloadUrl(), port, cancellation, PartialPath,
                    "location", "max-redirs = 6", "proto-redir = \"=https\"", "fail",
                    "speed-time = 30", "speed-limit = 1",
                    "max-filesize = " + Video.Size.ToString(CultureInfo.InvariantCulture),
                    "continue-at = \"-\"");
            }
            cancellation.ThrowIfCancellationRequested();
            if (BytesOnDisk() != Video.Size)
                throw new ArchiveSearchException("已下载的数据大小不完整，可以继续下载。");
            // Verify large files outside the UI thread before publishing the final filename.
            if (!String.IsNullOrEmpty(Video.Sha1))
            {
                verifyStarted();
                await Task.Run(() => VerifyHash(cancellation), cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(PartialPath, Destination);
        }
        try { File.Delete(MarkerPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void VerifyHash(CancellationToken cancellation)
    {
        using (var input = File.OpenRead(PartialPath))
        using (var sha1 = SHA1.Create())
        {
            var buffer = new byte[1024 * 1024];
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                sha1.TransformBlock(buffer, 0, count, buffer, 0);
            }
            sha1.TransformFinalBlock(new byte[0], 0, 0);
            string digest = BitConverter.ToString(sha1.Hash).Replace("-", "");
            if (!String.Equals(digest, Video.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new ArchiveSearchException("文件校验失败，请选择一个新的保存位置重新下载。");
        }
    }
}

internal sealed partial class MainWindow
{
    private CancellationTokenSource archiveFileLookup;
    private CancellationTokenSource archiveTransfer;
    private string archiveFileListId;
    private List<ArchiveVideoFile> archiveFiles;
    private ArchiveDownloadJob archiveJob;
    private bool resourceSaveDialogOpen;
    private bool archiveStopRequested;
    private bool archiveClosed;
    private Dictionary<string, object> archiveDownloadStatus;

    private string ArchiveJobPath
    {
        get { return Path.Combine(Path.GetDirectoryName(ApiKeyFilePath), "resource-download.json"); }
    }

    private void StopResourceDownloads()
    {
        archiveClosed = true;
        if (archiveFileLookup != null) archiveFileLookup.Cancel();
        if (archiveTransfer != null) archiveTransfer.Cancel();
        StopTorrentResources();
    }

    private async Task HandleArchiveDownloadMessage(string type, string id, Dictionary<string, object> message)
    {
        switch (type)
        {
            case "archive-download-files":
                await LoadArchiveFiles(id, ResourceMessageText(message, "identifier"));
                break;
            case "archive-download-start":
                int index;
                if (int.TryParse(ResourceMessageText(message, "index"), out index))
                    await ChooseArchiveDestination(id, index);
                break;
            case "archive-download-resume":
                if (archiveJob != null && archiveTransfer == null && torrentTransfer == null && !resourceSaveDialogOpen)
                    await RunArchiveDownload();
                break;
            case "archive-download-pause":
                if (archiveTransfer != null && !archiveTransfer.IsCancellationRequested)
                {
                    archiveTransfer.Cancel();
                    SendArchiveJob("stopping");
                }
                break;
            case "archive-download-stop":
            case "archive-download-cancel":
                StopArchiveDownload();
                break;
        }
    }

    private async Task LoadArchiveFiles(string id, string identifier)
    {
        if (!ArchiveVideoFile.IsIdentifier(identifier)) return;
        if (archiveFileLookup != null) archiveFileLookup.Cancel();
        var cancellation = new CancellationTokenSource();
        archiveFileLookup = cancellation;
        archiveFiles = null;
        archiveFileListId = id;
        var result = new Dictionary<string, object> { { "type", "archive-download-file-list" }, { "id", id } };
        try
        {
            string url = "https://archive.org/metadata/" + identifier + "/files";
            string data = await ArchiveHttpsClient.GetJsonAsync(SubtitleWorkbenchProgram.PrepareArchiveHttps(), url,
                LoadResourceProxyPort(), cancellation.Token);
            if (archiveFileLookup != cancellation) return;
            archiveFiles = ArchiveVideoFile.ReadList(data, identifier);
            var files = new List<object>();
            foreach (ArchiveVideoFile file in archiveFiles) files.Add(new { name = file.Name, size = file.Size, original = file.Original });
            result["files"] = files;
        }
        catch (OperationCanceledException) { return; }
        catch (ArchiveSearchException error) { result["error"] = error.Message; }
        catch { result["error"] = "无法读取影片文件列表，请重试。"; }
        finally
        {
            if (archiveFileLookup == cancellation) archiveFileLookup = null;
            cancellation.Dispose();
        }
        if (!archiveClosed && archiveFileListId == id) PostBridgeMessage(result);
    }

    private async Task ChooseArchiveDestination(string id, int index)
    {
        if (ResourceDownloadBlocksNewTask()) return;
        if (id != archiveFileListId || archiveFiles == null || index < 0 || index >= archiveFiles.Count)
            return;
        ArchiveVideoFile video = archiveFiles[index];
        resourceSaveDialogOpen = true;
        try
        {
            using (var picker = new SaveFileDialog
            {
                Title = "保存影片",
                FileName = video.SuggestedName(),
                Filter = "影片文件|*" + Path.GetExtension(video.Name),
                DefaultExt = Path.GetExtension(video.Name).TrimStart('.'),
                AddExtension = true,
                CheckPathExists = true,
                OverwritePrompt = false,
                RestoreDirectory = true
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                var job = new ArchiveDownloadJob { Video = video, Destination = picker.FileName };
                job.CheckDestination();
                File.WriteAllText(ArchiveJobPath, new JavaScriptSerializer().Serialize(job));
                archiveJob = job;
            }
        }
        catch (ArchiveSearchException error) { PostArchiveNotice(error.Message); return; }
        catch { PostArchiveNotice("无法使用该保存位置，请选择其他文件夹。"); return; }
        finally { resourceSaveDialogOpen = false; }
        await RunArchiveDownload();
    }

    private void RestoreArchiveDownload()
    {
        if (archiveJob != null) return;
        try
        {
            if (!File.Exists(ArchiveJobPath)) return;
            var job = new JavaScriptSerializer().Deserialize<ArchiveDownloadJob>(File.ReadAllText(ArchiveJobPath));
            if (job == null || job.Video == null || !job.Video.IsValid() ||
                String.IsNullOrWhiteSpace(job.Destination) || !Path.IsPathRooted(job.Destination)) return;
            if (File.Exists(job.Destination) && !File.Exists(job.PartialPath))
            {
                TryForgetArchiveJob(job);
                return;
            }
            archiveJob = job;
            SendArchiveJob("paused", publish: false);
        }
        catch { PostArchiveNotice("无法恢复先前的下载记录。"); }
    }

    private async Task RunArchiveDownload()
    {
        var job = archiveJob;
        var cancellation = new CancellationTokenSource();
        archiveTransfer = cancellation;
        archiveStopRequested = false;
        string finalState = "complete";
        string errorMessage = "";
        using (var timer = new System.Windows.Forms.Timer { Interval = 600 })
        {
            try
            {
                long previousBytes = job.BytesOnDisk();
                var sample = Stopwatch.StartNew();
                timer.Tick += (sender, args) =>
                {
                    if (cancellation.IsCancellationRequested) return;
                    long bytes;
                    try { bytes = job.BytesOnDisk(); }
                    catch (IOException) { return; }
                    catch (UnauthorizedAccessException) { return; }
                    double speed = Math.Max(0, bytes - previousBytes) / Math.Max(0.1, sample.Elapsed.TotalSeconds);
                    previousBytes = bytes;
                    sample.Restart();
                    SendArchiveJob("downloading", "", speed);
                };
                SendArchiveJob("downloading");
                timer.Start();
                await job.DownloadAsync(SubtitleWorkbenchProgram.PrepareArchiveHttps(), LoadResourceProxyPort(), cancellation.Token,
                    () => { timer.Stop(); SendArchiveJob("verifying"); });
            }
            catch (OperationCanceledException) { finalState = "paused"; }
            catch (ArchiveSearchException error) { finalState = "error"; errorMessage = error.Message; }
            catch (IOException) { finalState = "error"; errorMessage = "无法写入影片，请检查剩余空间和保存位置。"; }
            catch (UnauthorizedAccessException) { finalState = "error"; errorMessage = "没有保存文件的权限，请重新选择位置。"; }
            catch { finalState = "error"; errorMessage = "下载出现错误，可以重试。"; }
            finally
            {
                timer.Stop();
                archiveTransfer = null;
                cancellation.Dispose();
            }
        }
        if (archiveStopRequested)
        {
            archiveStopRequested = false;
            FinishArchiveDownload("stopped");
            return;
        }
        if (finalState == "complete")
        {
            TryForgetArchiveJob(job);
            FinishArchiveDownload(finalState);
            return;
        }
        SendArchiveJob(finalState, errorMessage);
    }

    private void StopArchiveDownload()
    {
        if (archiveJob == null || resourceSaveDialogOpen || archiveStopRequested) return;
        if (!TryForgetArchiveJob(archiveJob))
        {
            PostArchiveNotice("无法移除下载任务记录，请检查应用数据目录的权限。");
            return;
        }
        if (archiveTransfer != null)
        {
            archiveStopRequested = true;
            SendArchiveJob("stopping");
            archiveTransfer.Cancel();
        }
        else FinishArchiveDownload("stopped");
    }

    private void FinishArchiveDownload(string state)
    {
        ResetResourceDownloadSearch();
        SendArchiveJob(state);
        archiveJob = null;
        archiveDownloadStatus = null;
        PublishCurrentResourceDownload();
    }

    private void RefreshResourceDownloadJobs()
    {
        if (archiveJob != null && archiveTransfer == null && !File.Exists(ArchiveJobPath))
        {
            archiveJob = null;
            archiveDownloadStatus = null;
        }
        if (torrentJob != null && torrentTransfer == null && !File.Exists(TorrentJobPath))
        {
            torrentJob = null;
            torrentDownloadStatus = null;
        }
        RestoreArchiveDownload();
        RestoreTorrentDownload();
    }

    private bool ResourceDownloadBlocksNewTask()
    {
        if (resourceSaveDialogOpen) return true;
        RefreshResourceDownloadJobs();
        if (!PublishCurrentResourceDownload(reveal: true)) return false;
        PostArchiveNotice("请先完成或停止当前下载。");
        return true;
    }

    private bool PublishCurrentResourceDownload(bool reveal = false)
    {
        Dictionary<string, object> status;
        if (archiveTransfer != null) status = archiveDownloadStatus;
        else if (torrentTransfer != null) status = torrentDownloadStatus;
        else status = archiveDownloadStatus ?? torrentDownloadStatus;
        if (status == null) return false;
        var response = new Dictionary<string, object>(status) { { "reveal", reveal } };
        PostBridgeMessage(response);
        return true;
    }

    private void ResetResourceDownloadSearch()
    {
        archiveFiles = null;
        archiveFileListId = null;
        if (archiveFileLookup != null) archiveFileLookup.Cancel();
        if (resourceSearch != null) resourceSearch.Cancel();
    }

    private bool TryForgetArchiveJob(ArchiveDownloadJob job)
    {
        try
        {
            var saved = new JavaScriptSerializer().Deserialize<ArchiveDownloadJob>(File.ReadAllText(ArchiveJobPath));
            if (saved != null && saved.Video != null &&
                String.Equals(saved.Destination, job.Destination, StringComparison.OrdinalIgnoreCase) &&
                saved.Video.Identifier == job.Video.Identifier && saved.Video.Name == job.Video.Name)
                File.Delete(ArchiveJobPath);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private void SendArchiveJob(string state, string error = "", double speed = 0, bool publish = true)
    {
        if (archiveClosed || archiveJob == null) return;
        long bytes = 0;
        try { bytes = state == "complete" ? archiveJob.Video.Size : archiveJob.BytesOnDisk(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        archiveDownloadStatus = new Dictionary<string, object>
        {
            { "type", "archive-download-state" }, { "state", state }, { "error", error }, { "rate", speed },
            { "name", archiveJob.Video.Name }, { "path", archiveJob.Destination },
            { "total", archiveJob.Video.Size }, { "received", bytes }
        };
        if (publish) PostBridgeMessage(archiveDownloadStatus);
    }

    private void PostArchiveNotice(string text)
    {
        if (!archiveClosed) PostBridgeMessage(new Dictionary<string, object> { { "type", "resource-notice" }, { "message", text } });
    }
}
