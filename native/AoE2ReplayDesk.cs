using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AoE2ReplayDesk
{
    internal class ReplayException : Exception
    {
        public ReplayException(string message) : base(message) { }
        public ReplayException(string message, Exception inner) : base(message, inner) { }
    }

    internal sealed class ReplayUnavailableException : ReplayException
    {
        public ReplayUnavailableException(string message) : base(message) { }
    }

    internal sealed class DownloadCancelledException : ReplayException
    {
        public DownloadCancelledException() : base("任务已取消") { }
    }

    internal sealed class ReplayRequest
    {
        public string OriginalUrl;
        public string Provider;
        public long MatchId;
        public long? ProfileId;

        public string Key
        {
            get
            {
                return Provider + ":" + MatchId.ToString(CultureInfo.InvariantCulture) + ":" +
                    (ProfileId.HasValue ? ProfileId.Value.ToString(CultureInfo.InvariantCulture) : "");
            }
        }
    }

    internal sealed class InstallResult
    {
        public readonly List<string> Installed = new List<string>();
        public readonly List<string> Duplicates = new List<string>();
    }

    internal sealed class ReplayDownloader
    {
        private const long MaxArchiveBytes = 128L * 1024L * 1024L;
        private const long MaxRecordBytes = 256L * 1024L * 1024L;
        private const long MaxTotalBytes = 512L * 1024L * 1024L;
        private const int MaxMembers = 100;
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/138.0.0.0 Safari/537.36";

        private readonly Func<bool> isCancelled;
        private readonly Action<int> reportPercent;
        private readonly Action<string> log;
        private readonly object requestLock = new object();
        private HttpWebRequest activeRequest;

        public ReplayDownloader(Func<bool> isCancelled, Action<int> reportPercent, Action<string> log)
        {
            this.isCancelled = isCancelled;
            this.reportPercent = reportPercent;
            this.log = log;
        }

        public void Abort()
        {
            lock (requestLock)
            {
                if (activeRequest != null)
                {
                    try { activeRequest.Abort(); }
                    catch (WebException) { }
                    catch (InvalidOperationException) { }
                }
            }
        }

        public InstallResult Process(ReplayRequest request, string destination)
        {
            Directory.CreateDirectory(destination);
            CheckDestination(destination);

            List<long> profiles = new List<long>();
            if (request.ProfileId.HasValue)
            {
                profiles.Add(request.ProfileId.Value);
            }
            else
            {
                log("正在读取比赛玩家信息");
                profiles = FetchProfiles(request.MatchId);
            }

            string lastError = "没有找到可用录像";
            foreach (long profileId in profiles)
            {
                ThrowIfCancelled();
                string archivePath = null;
                try
                {
                    archivePath = DownloadArchive(request.MatchId, profileId);
                    return InstallArchive(archivePath, destination, request.MatchId);
                }
                catch (ReplayUnavailableException ex)
                {
                    lastError = ex.Message;
                    log("Profile " + profileId.ToString(CultureInfo.InvariantCulture) +
                        " 没有可用录像，尝试下一候选");
                }
                finally
                {
                    if (!String.IsNullOrEmpty(archivePath))
                    {
                        TryDelete(archivePath);
                    }
                }
            }
            throw new ReplayUnavailableException(lastError);
        }

        private List<long> FetchProfiles(long matchId)
        {
            string url = "https://data.aoe2companion.com/api/matches/" +
                matchId.ToString(CultureInfo.InvariantCulture);
            string json = DownloadText(url);
            Match idMatch = Regex.Match(json, "\\\"matchId\\\"\\s*:\\s*(\\d+)");
            long returnedId;
            if (!idMatch.Success || !Int64.TryParse(idMatch.Groups[1].Value, out returnedId) ||
                returnedId != matchId)
            {
                throw new ReplayException("公开比赛数据格式无效");
            }

            List<long> result = new List<long>();
            HashSet<long> seen = new HashSet<long>();
            MatchCollection matches = Regex.Matches(json, "\\\"profileId\\\"\\s*:\\s*(\\d+)");
            foreach (Match match in matches)
            {
                long profileId;
                if (Int64.TryParse(match.Groups[1].Value, out profileId) && profileId > 0 &&
                    seen.Add(profileId))
                {
                    result.Add(profileId);
                }
            }
            if (result.Count == 0)
            {
                throw new ReplayUnavailableException("比赛数据中没有可用玩家 ID");
            }
            return result;
        }

        private string DownloadText(string url)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ThrowIfCancelled();
                HttpWebRequest request = CreateRequest(url, "application/json,text/plain,*/*");
                SetActiveRequest(request);
                try
                {
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    using (MemoryStream memory = new MemoryStream())
                    {
                        byte[] buffer = new byte[32768];
                        int count;
                        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ThrowIfCancelled();
                            memory.Write(buffer, 0, count);
                            if (memory.Length > 3L * 1024L * 1024L)
                            {
                                throw new ReplayException("公开比赛数据响应异常大");
                            }
                        }
                        return Encoding.UTF8.GetString(memory.ToArray());
                    }
                }
                catch (WebException ex)
                {
                    if (isCancelled()) throw new DownloadCancelledException();
                    int status = GetStatusCode(ex);
                    if (status == 404)
                    {
                        throw new ReplayUnavailableException("公开比赛数据未找到该比赛");
                    }
                    lastError = ex;
                    if (!IsRetryable(status) || attempt == 2) break;
                    Thread.Sleep(700 * (attempt + 1));
                }
                finally
                {
                    ClearActiveRequest(request);
                }
            }
            throw new ReplayException("公开比赛数据请求失败：" + ErrorMessage(lastError), lastError);
        }

        private string DownloadArchive(long matchId, long profileId)
        {
            string query = "?gameId=" + matchId.ToString(CultureInfo.InvariantCulture) +
                "&profileId=" + profileId.ToString(CultureInfo.InvariantCulture) +
                "&matchId=" + matchId.ToString(CultureInfo.InvariantCulture);
            string url = "https://api.ageofempires.com/api/GameStats/AgeII/GetMatchReplay/" + query;
            Exception lastError = null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                ThrowIfCancelled();
                string tempPath = Path.Combine(Path.GetTempPath(),
                    "AoE2ReplayDesk_" + Guid.NewGuid().ToString("N") + ".zip");
                HttpWebRequest request = CreateRequest(url, "application/zip,*/*");
                request.ReadWriteTimeout = 45000;
                SetActiveRequest(request);
                try
                {
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.ContentLength > MaxArchiveBytes)
                        {
                            throw new ReplayException("录像 ZIP 超过 128 MiB 限制");
                        }
                        using (Stream source = response.GetResponseStream())
                        using (FileStream target = new FileStream(tempPath, FileMode.CreateNew,
                            FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[131072];
                            long downloaded = 0;
                            int count;
                            while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                ThrowIfCancelled();
                                downloaded += count;
                                if (downloaded > MaxArchiveBytes)
                                {
                                    throw new ReplayException("录像 ZIP 超过 128 MiB 限制");
                                }
                                target.Write(buffer, 0, count);
                                int percent = response.ContentLength > 0
                                    ? Math.Min(100, (int)(downloaded * 100L / response.ContentLength))
                                    : -1;
                                reportPercent(percent);
                            }
                        }
                    }
                    ValidateZip(tempPath);
                    return tempPath;
                }
                catch (WebException ex)
                {
                    TryDelete(tempPath);
                    if (isCancelled()) throw new DownloadCancelledException();
                    int status = GetStatusCode(ex);
                    log("HTTP 请求异常：" + ex.Message);
                    if (status == 404)
                    {
                        throw new ReplayUnavailableException("该比赛的录像不可用或已经过期");
                    }
                    lastError = ex;
                    if (!IsRetryable(status) || attempt == 2) break;
                    Thread.Sleep(700 * (attempt + 1));
                }
                catch
                {
                    TryDelete(tempPath);
                    throw;
                }
                finally
                {
                    ClearActiveRequest(request);
                }
            }
            throw new ReplayException("下载失败：" + ErrorMessage(lastError), lastError);
        }

        private InstallResult InstallArchive(string archivePath, string destination, long matchId)
        {
            InstallResult result = new InstallResult();
            try
            {
                using (FileStream file = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read))
                using (ZipArchive archive = new ZipArchive(file, ZipArchiveMode.Read, false))
                {
                    if (archive.Entries.Count > MaxMembers)
                    {
                        throw new ReplayException("ZIP 文件数量异常");
                    }
                    long totalSize = 0;
                    List<ZipArchiveEntry> recordings = new List<ZipArchiveEntry>();
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        ValidateEntry(entry);
                        totalSize += entry.Length;
                        if (entry.Length > MaxRecordBytes)
                        {
                            throw new ReplayException("ZIP 中单个文件超过 256 MiB 限制");
                        }
                        if (totalSize > MaxTotalBytes)
                        {
                            throw new ReplayException("ZIP 解压总大小超过 512 MiB 限制");
                        }
                        if (!IsDirectory(entry) &&
                            entry.FullName.EndsWith(".aoe2record", StringComparison.OrdinalIgnoreCase))
                        {
                            recordings.Add(entry);
                        }
                    }
                    if (recordings.Count == 0)
                    {
                        throw new ReplayUnavailableException("ZIP 中没有找到 .aoe2record 文件");
                    }

                    foreach (ZipArchiveEntry entry in recordings)
                    {
                        ThrowIfCancelled();
                        string originalName = SafeEntryName(entry.FullName);
                        string outputName = SanitizeFileName(originalName, matchId);
                        string tempPath = Path.Combine(destination,
                            ".aoe2-downloader-" + Guid.NewGuid().ToString("N") + ".tmp");
                        byte[] digest;
                        long size;
                        StageEntry(entry, tempPath, out digest, out size);
                        try
                        {
                            string duplicate = FindDuplicate(destination, digest, size);
                            if (duplicate != null)
                            {
                                result.Duplicates.Add(duplicate);
                                continue;
                            }
                            string finalPath = AvailablePath(Path.Combine(destination, outputName), digest);
                            File.Move(tempPath, finalPath);
                            result.Installed.Add(finalPath);
                        }
                        finally
                        {
                            TryDelete(tempPath);
                        }
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                throw new ReplayException("服务器响应不是有效的录像 ZIP", ex);
            }
            catch (IOException ex)
            {
                throw new ReplayException("录像解压失败：" + ex.Message, ex);
            }
            return result;
        }

        private void StageEntry(ZipArchiveEntry entry, string tempPath, out byte[] digest, out long size)
        {
            size = 0;
            using (SHA256 sha = SHA256.Create())
            using (Stream source = entry.Open())
            using (FileStream target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None))
            {
                byte[] buffer = new byte[131072];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ThrowIfCancelled();
                    size += count;
                    if (size > MaxRecordBytes)
                    {
                        throw new ReplayException("录像解压后超过 256 MiB 限制");
                    }
                    target.Write(buffer, 0, count);
                    sha.TransformBlock(buffer, 0, count, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                digest = sha.Hash;
            }
        }

        private string FindDuplicate(string destination, byte[] digest, long size)
        {
            foreach (string path in Directory.GetFiles(destination, "*.aoe2record"))
            {
                ThrowIfCancelled();
                FileInfo info = new FileInfo(path);
                if (info.Length != size) continue;
                byte[] existing = HashFile(path);
                if (EqualBytes(existing, digest)) return path;
            }
            return null;
        }

        private byte[] HashFile(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream file = File.OpenRead(path))
            {
                byte[] buffer = new byte[131072];
                int count;
                while ((count = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ThrowIfCancelled();
                    sha.TransformBlock(buffer, 0, count, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return sha.Hash;
            }
        }

        private static string AvailablePath(string desired, byte[] digest)
        {
            if (!File.Exists(desired)) return desired;
            string directory = Path.GetDirectoryName(desired);
            string stem = Path.GetFileNameWithoutExtension(desired);
            string extension = Path.GetExtension(desired);
            string hash = Hex(digest).Substring(0, 8);
            string candidate = Path.Combine(directory, stem + " [" + hash + "]" + extension);
            if (!File.Exists(candidate)) return candidate;
            int index = 2;
            while (true)
            {
                candidate = Path.Combine(directory,
                    stem + " [" + hash + "-" + index.ToString(CultureInfo.InvariantCulture) + "]" +
                    extension);
                if (!File.Exists(candidate)) return candidate;
                index++;
            }
        }

        private static void ValidateZip(string path)
        {
            try
            {
                using (FileStream file = File.OpenRead(path))
                using (ZipArchive archive = new ZipArchive(file, ZipArchiveMode.Read, false))
                {
                    int count = archive.Entries.Count;
                    if (count < 0) throw new InvalidDataException();
                }
            }
            catch (InvalidDataException ex)
            {
                throw new ReplayException("服务器响应不是有效的录像 ZIP", ex);
            }
        }

        private static void ValidateEntry(ZipArchiveEntry entry)
        {
            SafeEntryName(entry.FullName);
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
            {
                throw new ReplayException("ZIP 中包含符号链接");
            }
        }

        private static string SafeEntryName(string name)
        {
            string normalized = name.Replace('\\', '/');
            if (normalized.IndexOf('\0') >= 0 || normalized.StartsWith("/", StringComparison.Ordinal) ||
                normalized.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ReplayException("ZIP 中包含不安全路径");
            }
            string[] parts = normalized.Split('/');
            foreach (string part in parts)
            {
                if (part == ".." || part.IndexOf(':') >= 0)
                {
                    throw new ReplayException("ZIP 中包含不安全路径");
                }
            }
            string leaf = parts.Length == 0 ? "" : parts[parts.Length - 1];
            if (String.IsNullOrWhiteSpace(leaf))
            {
                if (normalized.EndsWith("/", StringComparison.Ordinal)) return "";
                throw new ReplayException("ZIP 中包含无效文件名");
            }
            return leaf;
        }

        private static string SanitizeFileName(string name, long matchId)
        {
            string invalid = new string(Path.GetInvalidFileNameChars());
            string pattern = "[" + Regex.Escape(invalid) + "\\x00-\\x1f]";
            string cleaned = Regex.Replace(name, pattern, "_").TrimEnd(' ', '.');
            if (!cleaned.EndsWith(".aoe2record", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = "Replay_" + matchId.ToString(CultureInfo.InvariantCulture) + ".aoe2record";
            }
            string stem = Path.GetFileNameWithoutExtension(cleaned).TrimEnd(' ', '.');
            if (String.IsNullOrEmpty(stem)) stem = "Replay_" + matchId.ToString(CultureInfo.InvariantCulture);
            string upper = stem.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL" ||
                Regex.IsMatch(upper, "^(COM|LPT)[1-9]$"))
            {
                stem = "_" + stem;
            }
            if (stem.Length > 180) stem = stem.Substring(0, 180);
            return stem + ".aoe2record";
        }

        private static bool IsDirectory(ZipArchiveEntry entry)
        {
            return entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                entry.FullName.EndsWith("\\", StringComparison.Ordinal);
        }

        private static bool EqualBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static string Hex(byte[] data)
        {
            StringBuilder builder = new StringBuilder(data.Length * 2);
            foreach (byte value in data) builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            return builder.ToString();
        }

        private static HttpWebRequest CreateRequest(string url, string accept)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.UserAgent = UserAgent;
            request.Accept = accept;
            request.AllowAutoRedirect = true;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 15000;
            request.ReadWriteTimeout = 45000;
            request.KeepAlive = true;
            return request;
        }

        private void SetActiveRequest(HttpWebRequest request)
        {
            lock (requestLock) activeRequest = request;
        }

        private void ClearActiveRequest(HttpWebRequest request)
        {
            lock (requestLock)
            {
                if (Object.ReferenceEquals(activeRequest, request)) activeRequest = null;
            }
        }

        private void ThrowIfCancelled()
        {
            if (isCancelled()) throw new DownloadCancelledException();
        }

        private static int GetStatusCode(WebException exception)
        {
            HttpWebResponse response = exception.Response as HttpWebResponse;
            return response == null ? 0 : (int)response.StatusCode;
        }

        private static bool IsRetryable(int status)
        {
            return status == 0 || status == 429 || status == 500 || status == 502 ||
                status == 503 || status == 504;
        }

        private static string ErrorMessage(Exception error)
        {
            return error == null ? "未知网络错误" : error.Message;
        }

        private static void CheckDestination(string destination)
        {
            string probe = Path.Combine(destination, ".aoe2-downloader-" + Guid.NewGuid().ToString("N") +
                ".tmp");
            try
            {
                using (FileStream file = new FileStream(probe, FileMode.CreateNew)) { }
            }
            catch (Exception ex)
            {
                throw new ReplayException("保存目录不可写：" + ex.Message, ex);
            }
            finally
            {
                TryDelete(probe);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class MainForm : Form
    {
        private static readonly Color Paper = Color.FromArgb(247, 245, 240);
        private static readonly Color Surface = Color.FromArgb(255, 255, 255);
        private static readonly Color Ink = Color.FromArgb(32, 36, 42);
        private static readonly Color Muted = Color.FromArgb(100, 105, 112);
        private static readonly Color Border = Color.FromArgb(216, 213, 205);
        private static readonly Color Teal = Color.FromArgb(15, 107, 98);
        private static readonly Color Coral = Color.FromArgb(188, 76, 48);
        private const string DefaultDestination =
            @"C:\Users\a\Games\Age of Empires 2 DE\76561199230386796\savegame";

        private readonly TextBox urlInput = new TextBox();
        private readonly TextBox destinationInput = new TextBox();
        private readonly Button pasteButton = new Button();
        private readonly Button clearButton = new Button();
        private readonly Button browseButton = new Button();
        private readonly Button openButton = new Button();
        private readonly Button startButton = new Button();
        private readonly Button cancelButton = new Button();
        private readonly ProgressBar progressBar = new ProgressBar();
        private readonly Label progressLabel = new Label();
        private readonly Label statusLabel = new Label();
        private readonly DataGridView queue = new DataGridView();
        private readonly TextBox activity = new TextBox();
        private readonly ToolTip toolTip = new ToolTip();

        private volatile bool cancelRequested;
        private bool running;
        private bool closePending;
        private volatile ReplayDownloader activeDownloader;

        public MainForm()
        {
            Text = "AoE2 录像下载器";
            Icon = SystemIcons.Application;
            BackColor = Paper;
            ForeColor = Ink;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(860, 680);
            ClientSize = new Size(1020, 760);
            AutoScaleMode = AutoScaleMode.Dpi;

            BuildInterface();
            destinationInput.Text = LoadDestination();
            FormClosing += OnFormClosing;
        }

        private void BuildInterface()
        {
            TableLayoutPanel shell = new TableLayoutPanel();
            shell.Dock = DockStyle.Fill;
            shell.Margin = new Padding(0);
            shell.Padding = new Padding(0);
            shell.ColumnCount = 1;
            shell.RowCount = 2;
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(shell);

            Panel header = new Panel();
            header.Dock = DockStyle.Fill;
            header.Margin = new Padding(0);
            header.BackColor = Color.FromArgb(252, 251, 248);
            header.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.DrawLine(new Pen(Border), 0, header.Height - 1, header.Width, header.Height - 1);
            };

            Label title = new Label();
            title.Text = "AoE2 Replay Desk";
            title.Font = new Font("Segoe UI", 20F, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(23, 26, 31);
            title.AutoSize = true;
            title.Location = new Point(28, 17);
            header.Controls.Add(title);

            Label subtitle = new Label();
            subtitle.Text = "DE 录像归档";
            subtitle.Font = new Font("Microsoft YaHei UI", 8.5F);
            subtitle.ForeColor = Muted;
            subtitle.AutoSize = true;
            subtitle.Location = new Point(30, 56);
            header.Controls.Add(subtitle);

            statusLabel.Text = "就绪";
            statusLabel.AutoSize = false;
            statusLabel.TextAlign = ContentAlignment.MiddleCenter;
            statusLabel.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            statusLabel.ForeColor = Teal;
            statusLabel.BackColor = Color.FromArgb(231, 241, 238);
            statusLabel.BorderStyle = BorderStyle.FixedSingle;
            statusLabel.Size = new Size(105, 32);
            statusLabel.Location = new Point(0, 26);
            header.Resize += delegate
            {
                statusLabel.Left = Math.Max(28, header.ClientSize.Width - statusLabel.Width - 28);
            };
            header.Controls.Add(statusLabel);
            shell.Controls.Add(header, 0, 0);

            Panel content = new Panel();
            content.Dock = DockStyle.Fill;
            content.Margin = new Padding(0);
            content.Padding = new Padding(28, 20, 28, 22);
            content.BackColor = Paper;
            shell.Controls.Add(content, 0, 1);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 1;
            layout.RowCount = 6;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 220));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));
            content.Controls.Add(layout);

            layout.Controls.Add(BuildInputPanel(), 0, 0);
            layout.Controls.Add(BuildActions(), 0, 1);
            layout.Controls.Add(BuildProgress(), 0, 2);
            layout.Controls.Add(BuildQueue(), 0, 3);

            Label activityTitle = SectionLabel("活动记录");
            activityTitle.Dock = DockStyle.Fill;
            activityTitle.TextAlign = ContentAlignment.BottomLeft;
            layout.Controls.Add(activityTitle, 0, 4);

            activity.Multiline = true;
            activity.ReadOnly = true;
            activity.ScrollBars = ScrollBars.Vertical;
            activity.BorderStyle = BorderStyle.FixedSingle;
            activity.BackColor = Surface;
            activity.ForeColor = Muted;
            activity.Dock = DockStyle.Fill;
            activity.Margin = new Padding(0, 5, 0, 0);
            layout.Controls.Add(activity, 0, 5);
        }

        private Control BuildInputPanel()
        {
            Panel panel = SurfacePanel();
            Label label = SectionLabel("录像链接");
            label.Location = new Point(16, 12);
            panel.Controls.Add(label);

            clearButton.Text = "清空";
            StyleButton(clearButton, false);
            clearButton.Size = new Size(70, 32);
            clearButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            clearButton.Location = new Point(panel.Width - 86, 8);
            clearButton.Click += delegate { if (!running) { urlInput.Clear(); queue.Rows.Clear(); activity.Clear(); } };
            panel.Controls.Add(clearButton);

            pasteButton.Text = "粘贴";
            StyleButton(pasteButton, false);
            pasteButton.Size = new Size(70, 32);
            pasteButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            pasteButton.Location = new Point(panel.Width - 164, 8);
            pasteButton.Click += delegate
            {
                if (!running && Clipboard.ContainsText())
                {
                    string prefix = String.IsNullOrWhiteSpace(urlInput.Text) ? "" : Environment.NewLine;
                    urlInput.AppendText(prefix + Clipboard.GetText().Trim());
                }
            };
            panel.Controls.Add(pasteButton);

            urlInput.Multiline = true;
            urlInput.ScrollBars = ScrollBars.Vertical;
            urlInput.AcceptsReturn = true;
            urlInput.BorderStyle = BorderStyle.FixedSingle;
            urlInput.BackColor = Surface;
            urlInput.ForeColor = Ink;
            urlInput.Font = new Font("Consolas", 9F);
            urlInput.Location = new Point(16, 48);
            urlInput.Size = new Size(panel.Width - 32, 102);
            urlInput.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            panel.Controls.Add(urlInput);
            toolTip.SetToolTip(urlInput,
                "支持 aoe.ms/replay 与 aoe2insights.com/match 链接，每行一个或直接批量粘贴");

            Label destinationLabel = SectionLabel("保存位置");
            destinationLabel.Location = new Point(16, 169);
            panel.Controls.Add(destinationLabel);

            destinationInput.BorderStyle = BorderStyle.FixedSingle;
            destinationInput.BackColor = Surface;
            destinationInput.ForeColor = Ink;
            destinationInput.Location = new Point(92, 164);
            destinationInput.Size = new Size(panel.Width - 150, 28);
            destinationInput.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            panel.Controls.Add(destinationInput);

            browseButton.Text = "...";
            StyleButton(browseButton, false);
            browseButton.Size = new Size(38, 29);
            browseButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            browseButton.Location = new Point(panel.Width - 54, 163);
            browseButton.Click += delegate { ChooseDestination(); };
            toolTip.SetToolTip(browseButton, "选择录像保存目录");
            panel.Controls.Add(browseButton);
            return panel;
        }

        private Control BuildActions()
        {
            Panel panel = new Panel();
            panel.Dock = DockStyle.Fill;
            panel.Margin = new Padding(0, 8, 0, 4);

            openButton.Text = "打开目录";
            StyleButton(openButton, false);
            openButton.Size = new Size(102, 36);
            openButton.Location = new Point(0, 0);
            openButton.Click += delegate { OpenDestination(); };
            panel.Controls.Add(openButton);

            startButton.Text = "▼  开始下载";
            StyleButton(startButton, true);
            startButton.Size = new Size(132, 36);
            startButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            startButton.Location = new Point(panel.Width - 132, 0);
            startButton.Click += delegate { StartDownloads(); };
            panel.Controls.Add(startButton);

            cancelButton.Text = "×  取消";
            StyleButton(cancelButton, false);
            cancelButton.ForeColor = Coral;
            cancelButton.Size = new Size(88, 36);
            cancelButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            cancelButton.Location = new Point(panel.Width - 228, 0);
            cancelButton.Enabled = false;
            cancelButton.Click += delegate { CancelDownloads(); };
            panel.Controls.Add(cancelButton);
            return panel;
        }

        private Control BuildProgress()
        {
            Panel panel = new Panel();
            panel.Dock = DockStyle.Fill;
            panel.Margin = new Padding(0);
            progressBar.Minimum = 0;
            progressBar.Maximum = 1;
            progressBar.Value = 0;
            progressBar.Style = ProgressBarStyle.Continuous;
            progressBar.Location = new Point(0, 7);
            progressBar.Size = new Size(panel.Width - 78, 8);
            progressBar.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            panel.Controls.Add(progressBar);
            progressLabel.Text = "0 / 0";
            progressLabel.ForeColor = Muted;
            progressLabel.TextAlign = ContentAlignment.MiddleRight;
            progressLabel.Size = new Size(68, 20);
            progressLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            progressLabel.Location = new Point(panel.Width - 68, 0);
            panel.Controls.Add(progressLabel);
            return panel;
        }

        private Control BuildQueue()
        {
            Panel panel = SurfacePanel();
            panel.Margin = new Padding(0, 4, 0, 4);
            Label title = SectionLabel("下载队列");
            title.Location = new Point(16, 10);
            panel.Controls.Add(title);

            queue.Location = new Point(0, 36);
            queue.Size = new Size(panel.Width, panel.Height - 36);
            queue.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            queue.BackgroundColor = Surface;
            queue.BorderStyle = BorderStyle.None;
            queue.AllowUserToAddRows = false;
            queue.AllowUserToDeleteRows = false;
            queue.AllowUserToResizeRows = false;
            queue.ReadOnly = true;
            queue.RowHeadersVisible = false;
            queue.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            queue.MultiSelect = false;
            queue.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            queue.EnableHeadersVisualStyles = false;
            queue.ColumnHeadersHeight = 35;
            queue.RowTemplate.Height = 34;
            queue.GridColor = Color.FromArgb(236, 233, 226);
            queue.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(240, 238, 232);
            queue.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
            queue.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft YaHei UI", 8.5F,
                FontStyle.Bold);
            queue.DefaultCellStyle.BackColor = Surface;
            queue.DefaultCellStyle.ForeColor = Ink;
            queue.DefaultCellStyle.SelectionBackColor = Color.FromArgb(220, 235, 231);
            queue.DefaultCellStyle.SelectionForeColor = Ink;
            queue.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 249, 246);
            queue.Columns.Add("match", "比赛 ID");
            queue.Columns.Add("source", "来源");
            queue.Columns.Add("status", "状态");
            queue.Columns.Add("detail", "文件 / 详情");
            queue.Columns[0].FillWeight = 17;
            queue.Columns[1].FillWeight = 18;
            queue.Columns[2].FillWeight = 17;
            queue.Columns[3].FillWeight = 48;
            panel.Controls.Add(queue);
            return panel;
        }

        private static Panel SurfacePanel()
        {
            Panel panel = new Panel();
            panel.Dock = DockStyle.Fill;
            panel.Margin = new Padding(0, 0, 0, 4);
            panel.BackColor = Surface;
            panel.BorderStyle = BorderStyle.FixedSingle;
            return panel;
        }

        private static Label SectionLabel(string text)
        {
            Label label = new Label();
            label.Text = text;
            label.AutoSize = true;
            label.ForeColor = Color.FromArgb(50, 54, 60);
            label.Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Bold);
            return label;
        }

        private static void StyleButton(Button button, bool primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? Teal : Color.FromArgb(197, 194, 186);
            button.BackColor = primary ? Teal : Surface;
            button.ForeColor = primary ? Color.White : Color.FromArgb(48, 52, 58);
            button.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            button.Cursor = Cursors.Hand;
        }

        private void ChooseDestination()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 AoE2 录像目录";
                dialog.SelectedPath = destinationInput.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK) destinationInput.Text = dialog.SelectedPath;
            }
        }

        private void OpenDestination()
        {
            string destination = String.IsNullOrWhiteSpace(destinationInput.Text)
                ? DefaultDestination : destinationInput.Text.Trim();
            try
            {
                Directory.CreateDirectory(destination);
                Process.Start("explorer.exe", "\"" + destination + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "无法打开目录", MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private void StartDownloads()
        {
            List<string> invalid;
            List<ReplayRequest> requests = ParseInput(urlInput.Text, out invalid);
            if (requests.Count == 0)
            {
                string message = invalid.Count > 0 ? String.Join(Environment.NewLine + Environment.NewLine,
                    invalid.ToArray()) : "请粘贴至少一个 HTTPS 录像链接。";
                MessageBox.Show(this, message, "没有有效链接", MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }
            foreach (string item in invalid) Log("无效链接：" + item);

            string destination = destinationInput.Text.Trim();
            if (String.IsNullOrWhiteSpace(destination))
            {
                MessageBox.Show(this, "请选择录像保存目录。", "保存位置为空",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try { Directory.CreateDirectory(destination); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "目录不可用", MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }
            SaveDestination(destination);

            queue.Rows.Clear();
            foreach (ReplayRequest request in requests)
            {
                queue.Rows.Add(request.MatchId.ToString(CultureInfo.InvariantCulture), request.Provider,
                    "等待中", "");
            }
            progressBar.Maximum = requests.Count;
            progressBar.Value = 0;
            progressLabel.Text = "0 / " + requests.Count.ToString(CultureInfo.InvariantCulture);
            cancelRequested = false;
            SetRunning(true);

            Task.Factory.StartNew(delegate { RunQueue(requests, destination); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void RunQueue(List<ReplayRequest> requests, string destination)
        {
            int succeeded = 0;
            int skipped = 0;
            int failed = 0;
            int completed = 0;
            activeDownloader = new ReplayDownloader(
                delegate { return cancelRequested; },
                delegate(int percent)
                {
                    int row = completed;
                    Ui(delegate
                    {
                        if (row < queue.Rows.Count)
                            queue.Rows[row].Cells[2].Value = percent >= 0
                                ? "下载 " + percent.ToString(CultureInfo.InvariantCulture) + "%" : "下载中";
                    });
                },
                delegate(string message) { Log(message); });

            for (int row = 0; row < requests.Count; row++)
            {
                if (cancelRequested) break;
                ReplayRequest request = requests[row];
                int currentRow = row;
                Log("[" + request.MatchId.ToString(CultureInfo.InvariantCulture) + "] 来源：" +
                    request.Provider);
                Ui(delegate
                {
                    queue.Rows[currentRow].Cells[2].Value = "连接中";
                    statusLabel.Text = "比赛 " + request.MatchId.ToString(CultureInfo.InvariantCulture);
                });
                try
                {
                    InstallResult result = activeDownloader.Process(request, destination);
                    string detail;
                    string status;
                    if (result.Installed.Count > 0)
                    {
                        succeeded++;
                        status = "已安装";
                        detail = JoinFileNames(result.Installed);
                        if (result.Duplicates.Count > 0)
                            detail += "；另跳过 " + result.Duplicates.Count.ToString(CultureInfo.InvariantCulture) +
                                " 个重复文件";
                    }
                    else
                    {
                        skipped++;
                        status = "已存在";
                        detail = JoinFileNames(result.Duplicates);
                    }
                    CompleteRow(currentRow, status, detail, ++completed, requests.Count);
                }
                catch (DownloadCancelledException)
                {
                    CompleteRow(currentRow, "已取消", "", ++completed, requests.Count);
                    break;
                }
                catch (ReplayException ex)
                {
                    failed++;
                    CompleteRow(currentRow, "失败", ex.Message, ++completed, requests.Count);
                    Log("[" + request.MatchId.ToString(CultureInfo.InvariantCulture) + "] 失败：" +
                        ex.Message);
                }
                catch (Exception ex)
                {
                    failed++;
                    CompleteRow(currentRow, "失败", "未知错误：" + ex.Message, ++completed,
                        requests.Count);
                }
            }

            activeDownloader = null;
            int finalSucceeded = succeeded;
            int finalSkipped = skipped;
            int finalFailed = failed;
            Ui(delegate
            {
                statusLabel.Text = cancelRequested ? "已取消" :
                    (finalFailed > 0 ? "完成 · " + finalFailed.ToString(CultureInfo.InvariantCulture) +
                    " 个失败" : "全部完成");
                SetRunning(false);
                Log("完成：安装 " + finalSucceeded.ToString(CultureInfo.InvariantCulture) +
                    "，已存在 " + finalSkipped.ToString(CultureInfo.InvariantCulture) + "，失败 " +
                    finalFailed.ToString(CultureInfo.InvariantCulture));
                if (closePending) Close();
            });
        }

        private void CompleteRow(int row, string status, string detail, int completed, int total)
        {
            Ui(delegate
            {
                queue.Rows[row].Cells[2].Value = status;
                queue.Rows[row].Cells[3].Value = detail;
                queue.Rows[row].Cells[2].Style.ForeColor = status == "已安装" ? Teal :
                    (status == "失败" ? Coral : Muted);
                progressBar.Value = Math.Min(progressBar.Maximum, completed);
                progressLabel.Text = completed.ToString(CultureInfo.InvariantCulture) + " / " +
                    total.ToString(CultureInfo.InvariantCulture);
            });
        }

        private void CancelDownloads()
        {
            cancelRequested = true;
            cancelButton.Enabled = false;
            statusLabel.Text = "正在取消";
            ReplayDownloader downloader = activeDownloader;
            if (downloader != null) downloader.Abort();
        }

        private void SetRunning(bool value)
        {
            running = value;
            startButton.Enabled = !value;
            cancelButton.Enabled = value;
            urlInput.ReadOnly = value;
            destinationInput.ReadOnly = value;
            pasteButton.Enabled = !value;
            clearButton.Enabled = !value;
            browseButton.Enabled = !value;
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!running) return;
            DialogResult result = MessageBox.Show(this, "取消当前任务并关闭窗口？", "下载仍在进行",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (result == DialogResult.Yes)
            {
                closePending = true;
                CancelDownloads();
            }
            e.Cancel = true;
        }

        private void Ui(Action action)
        {
            if (IsDisposed || Disposing) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private void Log(string message)
        {
            if (InvokeRequired)
            {
                Ui(delegate { Log(message); });
                return;
            }
            activity.AppendText(message + Environment.NewLine);
        }

        private static List<ReplayRequest> ParseInput(string text, out List<string> invalid)
        {
            List<ReplayRequest> result = new List<ReplayRequest>();
            invalid = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MatchCollection matches = Regex.Matches(text, "https://[^\\s<>\\\"']+",
                RegexOptions.IgnoreCase);
            foreach (Match match in matches)
            {
                string url = match.Value.TrimEnd(',', '，', ';', '；', '.', '。', '!', '！', ')', '）',
                    ']', '】', '}');
                try
                {
                    ReplayRequest request = ParseUrl(url);
                    if (seen.Add(request.Key)) result.Add(request);
                }
                catch (ReplayException ex)
                {
                    invalid.Add(url + Environment.NewLine + ex.Message);
                }
            }
            return result;
        }

        private static ReplayRequest ParseUrl(string rawUrl)
        {
            Uri uri;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new ReplayException("仅支持有效的 HTTPS 链接");
            if (!String.IsNullOrEmpty(uri.UserInfo) || (!uri.IsDefaultPort && uri.Port != 443))
                throw new ReplayException("URL 中不能包含账号信息或自定义端口");

            string host = uri.Host.TrimEnd('.').ToLowerInvariant();
            if (host == "aoe.ms" || host == "www.aoe.ms")
            {
                if (uri.AbsolutePath.TrimEnd('/').ToLowerInvariant() != "/replay")
                    throw new ReplayException("这不是 aoe.ms 录像链接");
                Dictionary<string, string> query = ParseQuery(uri.Query);
                long gameId = PositiveId(query, "gameId");
                long profileId = PositiveId(query, "profileId");
                return new ReplayRequest
                {
                    OriginalUrl = rawUrl,
                    Provider = "aoe.ms",
                    MatchId = gameId,
                    ProfileId = profileId
                };
            }
            if (host == "api.ageofempires.com")
            {
                if (uri.AbsolutePath.ToLowerInvariant().IndexOf("getmatchreplay", StringComparison.Ordinal) < 0)
                    throw new ReplayException("这不是 Age of Empires 录像接口");
                Dictionary<string, string> query = ParseQuery(uri.Query);
                long gameId = PositiveId(query, "gameId");
                long profileId = PositiveId(query, "profileId");
                return new ReplayRequest
                {
                    OriginalUrl = rawUrl,
                    Provider = "AoE API",
                    MatchId = gameId,
                    ProfileId = profileId
                };
            }
            if (host == "aoe2insights.com" || host == "www.aoe2insights.com")
            {
                Match match = Regex.Match(uri.AbsolutePath, "^/match/(\\d+)/?$",
                    RegexOptions.IgnoreCase);
                long matchId;
                if (!match.Success || !Int64.TryParse(match.Groups[1].Value, out matchId) || matchId <= 0)
                    throw new ReplayException("这不是 AoE2Insights 比赛链接");
                return new ReplayRequest
                {
                    OriginalUrl = rawUrl,
                    Provider = "AoE2Insights",
                    MatchId = matchId,
                    ProfileId = null
                };
            }
            throw new ReplayException("暂不支持域名：" + host);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            string value = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
            foreach (string pair in value.Split('&'))
            {
                if (String.IsNullOrEmpty(pair)) continue;
                string[] parts = pair.Split(new char[] { '=' }, 2);
                string key = Uri.UnescapeDataString(parts[0].Replace("+", " "));
                string item = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace("+", " ")) : "";
                if (result.ContainsKey(key)) throw new ReplayException("URL 查询参数重复");
                result[key] = item;
            }
            return result;
        }

        private static long PositiveId(Dictionary<string, string> query, string key)
        {
            string value;
            long result;
            if (!query.TryGetValue(key, out value) || !Regex.IsMatch(value, "^[0-9]+$") ||
                !Int64.TryParse(value, out result) || result <= 0)
                throw new ReplayException(key + " 必须是正整数");
            return result;
        }

        private static string JoinFileNames(List<string> paths)
        {
            List<string> names = new List<string>();
            foreach (string path in paths) names.Add(Path.GetFileName(path));
            return String.Join(", ", names.ToArray());
        }

        private static string SettingsPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AoE2ReplayDesk", "destination.txt");
        }

        private static string LoadDestination()
        {
            try
            {
                string path = SettingsPath();
                if (File.Exists(path))
                {
                    string value = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (!String.IsNullOrWhiteSpace(value)) return value;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return DefaultDestination;
        }

        private static void SaveDestination(string destination)
        {
            try
            {
                string path = SettingsPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, destination, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
