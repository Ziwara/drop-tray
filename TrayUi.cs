using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using QRCoder;

static class TrayUi
{
    static readonly Color Bg = Color.FromArgb(0x18, 0x18, 0x18);
    static readonly Color Panel = Color.FromArgb(0x18, 0x18, 0x18);
    static readonly Color Line = Color.White;
    static readonly Color Accent = Color.FromArgb(0x00, 0xFF, 0xFF);
    static readonly Color Muted = Color.FromArgb(0xB8, 0xB8, 0xB8);
    static readonly Color ErrColor = Color.FromArgb(0xFF, 0x55, 0x55);

    public static void Run(
        string url,
        int port,
        string uploadDir,
        string outboxDir,
        Action stopServer,
        Func<string> resetConnection,
        Func<TransferTracker.Snapshot?>? getTransfer = null)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            if (e.Exception is InvalidOperationException)
                return;
        };

        using var fontAssets = PixelFontAssets.Load();
        using var context = new MainContext(
            url, port, uploadDir, outboxDir, stopServer, resetConnection, getTransfer, fontAssets);
        Application.Run(context);
    }

    sealed class MainContext : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu;
        readonly Icon appIcon;
        readonly string uploadDir;
        readonly string outboxDir;
        readonly Action stopServer;
        readonly Func<string> resetConnection;
        readonly Func<TransferTracker.Snapshot?>? getTransfer;
        readonly PixelFontAssets fonts;
        readonly System.Windows.Forms.Timer transferTimer;
        readonly object historyLock = new();
        readonly List<TransferHistoryEntry> history = new();

        string currentUrl;
        MainWindow? mainForm;
        long lastSeenTransferMs;
        long? completedAtMs;
        volatile TransferViewState? outgoingState;
        string? activeIncomingKey;
        volatile bool isExiting;

        public MainContext(
            string url,
            int port,
            string uploadDir,
            string outboxDir,
            Action stopServer,
            Func<string> resetConnection,
            Func<TransferTracker.Snapshot?>? getTransfer,
            PixelFontAssets fonts)
        {
            currentUrl = url;
            this.uploadDir = uploadDir;
            this.outboxDir = outboxDir;
            this.stopServer = stopServer;
            this.resetConnection = resetConnection;
            this.getTransfer = getTransfer;
            this.fonts = fonts;

            appIcon = LoadAppIcon();

            menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                BackColor = Bg,
                ForeColor = Line,
                Font = fonts.Body(1.0f),
                Renderer = new PixelMenuRenderer()
            };
            menu.Items.Add("Show QR", null, (_, _) => ShowQr());
            menu.Items.Add("Copy link", null, (_, _) => CopyLink());
            menu.Items.Add("Reset QR (new link)", null, (_, _) => ResetQr());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open Outbox (to phone)", null, (_, _) => OpenFolder(outboxDir));
            menu.Items.Add("Open Received", null, (_, _) => OpenFolder(uploadDir));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (_, _) => Exit());

            tray = new NotifyIcon
            {
                Icon = appIcon,
                Text = $"DropTray (:{port})",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.DoubleClick += (_, _) => ShowQr();

            transferTimer = new System.Windows.Forms.Timer { Interval = 200 };
            transferTimer.Tick += (_, _) => PollTransferTracker();
            transferTimer.Start();

            ShowQr();
        }

        void PollTransferTracker()
        {
            if (isExiting) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var outState = outgoingState;
            if (outState is not null)
            {
                if (outState.CompletedAtMs is not null && nowMs - outState.CompletedAtMs.Value >= 2500)
                {
                    outgoingState = null;
                    mainForm?.SetTransferState(null);
                }
                else
                {
                    mainForm?.SetTransferState(outState);
                    return;
                }
            }

            if (getTransfer is null) return;
            var snap = getTransfer();
            if (snap is null) return;

            string key = $"{snap.FileName}|{snap.UpdatedUtcMs}";
            if (snap.UpdatedUtcMs != lastSeenTransferMs)
            {
                lastSeenTransferMs = snap.UpdatedUtcMs;
                completedAtMs = snap.Done || snap.Error is not null ? nowMs : null;

                if (snap.Done || snap.Error is not null)
                {
                    RecordHistory(
                        direction: "IN",
                        fileName: snap.FileName,
                        status: snap.Error is not null ? $"FAIL: {snap.Error}" : $"OK ({FormatBytes(snap.Sent)})",
                        isError: snap.Error is not null,
                        dedupeKey: key);
                }
            }

            if (completedAtMs is not null && nowMs - completedAtMs.Value >= 2500)
            {
                mainForm?.SetTransferState(null);
                return;
            }

            string heading = snap.Error is not null
                ? "UPLOAD FAILED"
                : snap.Done
                    ? "UPLOAD COMPLETE"
                    : "RECEIVING FILE";

            string detail = snap.Error is not null
                ? $"{snap.FileName} — {snap.Error}"
                : snap.Total is > 0
                    ? $"{snap.FileName}  {FormatBytes(snap.Sent)} / {FormatBytes(snap.Total.Value)}"
                    : $"{snap.FileName}  {FormatBytes(snap.Sent)}";

            double? ratio = snap.Error is not null || snap.Done
                ? 1.0
                : snap.Total is > 0
                    ? Math.Clamp((double)snap.Sent / snap.Total.Value, 0.0, 1.0)
                    : null;

            mainForm?.SetTransferState(new TransferViewState(
                heading,
                detail,
                ratio,
                IsError: snap.Error is not null,
                CompletedAtMs: completedAtMs));
        }

        void RecordHistory(string direction, string fileName, string status, bool isError, string? dedupeKey = null)
        {
            if (isExiting) return;
            TransferHistoryEntry[] snapshot;
            lock (historyLock)
            {
                if (dedupeKey is not null && activeIncomingKey == dedupeKey) return;
                if (dedupeKey is not null) activeIncomingKey = dedupeKey;

                history.Insert(0, new TransferHistoryEntry(
                    DateTime.Now.ToString("HH:mm"),
                    direction,
                    fileName,
                    status,
                    isError));
                if (history.Count > 30) history.RemoveAt(history.Count - 1);
                snapshot = history.ToArray();
            }

            var form = mainForm;
            if (form is null || form.IsDisposed || form.IsExiting) return;

            try
            {
                if (form.IsHandleCreated && form.InvokeRequired)
                    form.BeginInvoke(() => { if (!form.IsDisposed && !form.IsExiting) form.SetHistory(snapshot); });
                else
                    form.SetHistory(snapshot);
            }
            catch { }
        }

        void ShowQr()
        {
            if (isExiting) return;
            if (mainForm is { IsDisposed: false })
            {
                mainForm.Show();
                mainForm.BringToFront();
                mainForm.Activate();
                return;
            }

            var form = new MainWindow(
                appIcon,
                fonts,
                currentUrl,
                onCopy: () => { CopyLink(); return "Copied link."; },
                onReset: () =>
                {
                    ResetQr();
                    return (currentUrl, "New QR & token generated.");
                },
                onOpenOutbox: () => OpenFolder(outboxDir),
                onOpenReceived: () => OpenFolder(uploadDir),
                onStageFiles: paths =>
                {
                    var valid = paths.Where(File.Exists).ToArray();
                    if (valid.Length == 0) return "No valid files to stage.";

                    _ = Task.Run(() =>
                    {
                        foreach (var src in valid)
                        {
                            if (isExiting) break;
                            var info = new FileInfo(src);
                            string dest = GetUniqueDestination(outboxDir, info.Name);

                            try
                            {
                                outgoingState = new TransferViewState(
                                    "STAGING FILE",
                                    $"{info.Name}  0 / {FormatBytes(info.Length)}",
                                    0.0,
                                    IsError: false,
                                    CompletedAtMs: null);

                                const int bufSize = 1048576;
                                using var input = new FileStream(
                                    src, FileMode.Open, FileAccess.Read, FileShare.Read, bufSize, useAsync: true);
                                using var output = new FileStream(
                                    dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufSize, useAsync: true);

                                var buf = new byte[bufSize];
                                long copied = 0;
                                long lastReportMs = 0;
                                int read;
                                while ((read = input.Read(buf, 0, buf.Length)) > 0)
                                {
                                    output.Write(buf, 0, read);
                                    copied += read;

                                    long now = Environment.TickCount64;
                                    if (now - lastReportMs >= 200 || copied == info.Length)
                                    {
                                        lastReportMs = now;
                                        outgoingState = new TransferViewState(
                                            "STAGING FILE",
                                            $"{info.Name}  {FormatBytes(copied)} / {FormatBytes(info.Length)}",
                                            info.Length > 0 ? (double)copied / info.Length : 1.0,
                                            IsError: false,
                                            CompletedAtMs: null);
                                    }
                                }

                                outgoingState = new TransferViewState(
                                    "STAGED TO OUTBOX",
                                    $"{info.Name}  ({FormatBytes(info.Length)})",
                                    1.0,
                                    IsError: false,
                                    CompletedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                                RecordHistory("OUT", info.Name, $"STAGED ({FormatBytes(info.Length)})", false);
                            }
                            catch (Exception ex)
                            {
                                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                                outgoingState = new TransferViewState(
                                    "STAGE FAILED",
                                    $"{info.Name} — {ex.Message}",
                                    1.0,
                                    IsError: true,
                                    CompletedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                                RecordHistory("OUT", info.Name, $"FAIL: {ex.Message}", true);
                            }
                        }
                    });

                    return valid.Length == 1
                        ? "Staging 1 file in background..."
                        : $"Staging {valid.Length} files in background...";
                });

            TransferHistoryEntry[] initialHistory;
            lock (historyLock) initialHistory = history.ToArray();
            form.SetHistory(initialHistory);

            mainForm = form;
            form.Show();
        }

        void CopyLink()
        {
            try { Clipboard.SetText(currentUrl); }
            catch { }
        }

        void ResetQr()
        {
            currentUrl = resetConnection();
            CopyLink();
        }

        static void OpenFolder(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        void Exit()
        {
            if (isExiting) return;
            isExiting = true;

            transferTimer.Stop();
            transferTimer.Dispose();

            tray.Visible = false;
            tray.ContextMenuStrip = null;

            var form = mainForm;
            mainForm = null;
            if (form is { IsDisposed: false })
            {
                form.PrepareForExit();
                try { form.Close(); } catch { }
                try { form.Dispose(); } catch { }
            }

            try { tray.Dispose(); } catch { }
            try { menu.Dispose(); } catch { }
            try { appIcon.Dispose(); } catch { }
            try { stopServer(); } catch { }

            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Exit();
            base.Dispose(disposing);
        }

        static Icon LoadAppIcon()
        {
            using var img = LoadEmbeddedImage("assets.tablogo.png") ?? LoadEmbeddedImage("assets.logo.png");
            if (img is Bitmap bmp)
            {
                IntPtr hIcon = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
                finally { DestroyIcon(hIcon); }
            }
            return (Icon)SystemIcons.Application.Clone();
        }

        internal static Image? LoadEmbeddedImage(string logicalName)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName);
            if (s is null) return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            ms.Position = 0;
            return Image.FromStream(ms);
        }

        static string GetUniqueDestination(string dir, string fileName)
        {
            string safe = string.Concat(fileName.Split(Path.GetInvalidFileNameChars()));
            if (string.IsNullOrWhiteSpace(safe)) safe = "file";
            string dest = Path.Combine(dir, safe);
            string stem = Path.GetFileNameWithoutExtension(safe);
            string ext = Path.GetExtension(safe);
            for (int i = 1; File.Exists(dest); i++)
                dest = Path.Combine(dir, $"{stem} ({i}){ext}");
            return dest;
        }

        static string FormatBytes(long bytes)
        {
            if (bytes >= 1_000_000_000) return $"{bytes / 1_000_000_000.0:0.0} GB";
            if (bytes >= 1_000_000) return $"{bytes / 1_000_000.0:0.0} MB";
            return $"{Math.Max(1, (bytes + 999) / 1000)} KB";
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);
    }

    sealed record TransferViewState(
        string Heading,
        string Detail,
        double? Ratio,
        bool IsError,
        long? CompletedAtMs);

    sealed record TransferHistoryEntry(
        string Time,
        string Direction,
        string FileName,
        string Status,
        bool IsError);

    sealed class MainWindow : Form
    {
        const int BaseWidth = 356;
        const int BaseHeight = 500;

        readonly PixelFontAssets fonts;
        readonly string initialUrl;
        readonly Func<string> onCopy;
        readonly Func<(string Url, string Status)> onReset;
        readonly Action onOpenOutbox;
        readonly Action onOpenReceived;
        readonly Func<string[], string> onStageFiles;

        float uiScale;
        string currentUrl;
        bool showingTransfers;
        TransferViewState? activeTransfer;
        TransferHistoryEntry[] latestHistory = Array.Empty<TransferHistoryEntry>();

        public bool IsExiting { get; private set; }

        PictureBox qrBox = null!;
        TextBox urlBox = null!;
        Panel qrTabPanel = null!;
        Panel transfersTabPanel = null!;
        Button tabQrBtn = null!;
        Button tabTransfersBtn = null!;
        Label dropZone = null!;
        Label statusLbl = null!;
        Panel transferCard = null!;
        Label transferTitle = null!;
        Label transferDetail = null!;
        Panel transferTrack = null!;
        Panel transferFill = null!;
        ListBox historyList = null!;

        int S(int v) => (int)Math.Round(v * uiScale);

        public MainWindow(
            Icon appIcon,
            PixelFontAssets fonts,
            string initialUrl,
            Func<string> onCopy,
            Func<(string Url, string Status)> onReset,
            Action onOpenOutbox,
            Action onOpenReceived,
            Func<string[], string> onStageFiles)
        {
            this.fonts = fonts;
            this.initialUrl = initialUrl;
            currentUrl = initialUrl;
            this.onCopy = onCopy;
            this.onReset = onReset;
            this.onOpenOutbox = onOpenOutbox;
            this.onOpenReceived = onOpenReceived;
            this.onStageFiles = onStageFiles;

            Text = "DropTray";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            ForeColor = Line;
            Icon = appIcon;
            KeyPreview = true;
            KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };

            var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            uiScale = screen.Height >= 1150 ? 1.3f : 1.0f;

            BuildLayout();

            FormClosing += (_, e) =>
            {
                if (!IsExiting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
        }

        public void PrepareForExit()
        {
            IsExiting = true;
            DisableDragDropSafely();
        }

        void DisableDragDropSafely()
        {
            if (dropZone is null || dropZone.IsDisposed) return;
            try
            {
                if (dropZone.IsHandleCreated && !dropZone.InvokeRequired)
                    dropZone.AllowDrop = false;
            }
            catch (InvalidOperationException) { }
        }

        void BuildLayout()
        {
            if (IsExiting || IsDisposed) return;

            DisableDragDropSafely();
            qrBox?.Image?.Dispose();

            SuspendLayout();
            foreach (Control c in Controls)
            {
                if (c is PictureBox pb) pb.Image?.Dispose();
            }
            Controls.Clear();

            var headerFont = fonts.Header(uiScale);
            var bodyFont = fonts.Body(uiScale);
            var smallFont = fonts.Small(uiScale);
            Font = bodyFont;

            int pad = S(14);
            int innerW = S(328);
            int ctrlW = S(324);

            ClientSize = new Size(S(BaseWidth), statusLbl?.Visible == true ? S(BaseHeight) + S(18) : S(BaseHeight));

            // Header card
            var header = new Panel
            {
                Location = new Point(pad, S(12)),
                Size = new Size(innerW, S(46)),
                BackColor = Panel
            };
            header.Paint += (_, e) => DrawPixelCard(e.Graphics, header.ClientRectangle, Line, shadow: Math.Max(2, S(4)));

            int logoSz = S(24);
            var logoBox = new PictureBox
            {
                Location = new Point(S(12), (S(42) - logoSz) / 2),
                Size = new Size(logoSz, logoSz),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Bg,
                Image = MainContext.LoadEmbeddedImage("assets.logo.png")
            };
            var titleLbl = new Label
            {
                Text = "DROPTRAY",
                ForeColor = Line,
                Font = headerFont,
                Location = new Point(S(44), S(10)),
                Size = new Size(S(155), S(26)),
                BackColor = Bg
            };
            var scaleLbl = new Label
            {
                Text = uiScale > 1.05f ? "[1.3X]" : "[1X]",
                ForeColor = uiScale > 1.05f ? Accent : Muted,
                Font = smallFont,
                Location = new Point(S(220), S(14)),
                Size = new Size(S(50), S(18)),
                TextAlign = ContentAlignment.MiddleRight,
                BackColor = Bg,
                Cursor = Cursors.Hand
            };
            scaleLbl.Click += (_, _) =>
            {
                uiScale = uiScale > 1.05f ? 1.0f : 1.3f;
                BuildLayout();
                SetHistory(latestHistory);
                SetTransferState(activeTransfer);
            };

            var tagLbl = new Label
            {
                Text = "[LAN]",
                ForeColor = Accent,
                Font = smallFont,
                Location = new Point(S(266), S(14)),
                Size = new Size(S(50), S(18)),
                TextAlign = ContentAlignment.MiddleRight,
                BackColor = Bg
            };
            header.Controls.AddRange(new Control[] { logoBox, titleLbl, scaleLbl, tagLbl });

            // Tabs
            int tabY = S(66);
            int tabH = S(30);
            int tabW = S(160);
            tabQrBtn = MakeButton("QR LINK", active: !showingTransfers, smallFont, new Point(pad, tabY), new Size(tabW, tabH));
            tabTransfersBtn = MakeButton("TRANSFERS", active: showingTransfers, smallFont, new Point(pad + S(168), tabY), new Size(tabW, tabH));
            tabQrBtn.Click += (_, _) => SwitchTab(showTransfers: false);
            tabTransfersBtn.Click += (_, _) => SwitchTab(showTransfers: true);

            int tabPanelY = S(104);
            int tabPanelH = S(326);

            // QR Tab
            qrTabPanel = new Panel
            {
                Location = new Point(pad, tabPanelY),
                Size = new Size(innerW, tabPanelH),
                BackColor = Bg,
                Visible = !showingTransfers
            };

            var qrFrame = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(innerW, S(250)),
                BackColor = Panel
            };
            qrFrame.Paint += (_, e) => DrawPixelCard(e.Graphics, qrFrame.ClientRectangle, Line, shadow: Math.Max(2, S(4)));

            int qrSize = S(216);
            int frameInnerW = qrFrame.Width - S(4);
            int frameInnerH = qrFrame.Height - S(4);
            qrBox = new PictureBox
            {
                Location = new Point(S(2) + (frameInnerW - qrSize) / 2, S(2) + (frameInnerH - qrSize) / 2),
                Size = new Size(qrSize, qrSize),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Bg,
                Image = MakeQr(currentUrl, qrSize)
            };
            qrFrame.Controls.Add(qrBox);

            urlBox = new TextBox
            {
                ReadOnly = true,
                Text = currentUrl,
                Location = new Point(0, S(260)),
                Size = new Size(ctrlW, S(26)),
                BackColor = Panel,
                ForeColor = Accent,
                BorderStyle = BorderStyle.FixedSingle,
                Font = smallFont,
                Cursor = Cursors.Hand
            };
            urlBox.Click += (_, _) => SetStatus(onCopy());

            var resetBtn = MakeButton("RESET QR", active: true, smallFont, new Point(0, S(292)), new Size(ctrlW, S(32)));
            resetBtn.Click += (_, _) =>
            {
                var res = onReset();
                currentUrl = res.Url;
                qrBox.Image?.Dispose();
                qrBox.Image = MakeQr(res.Url, qrSize);
                urlBox.Text = res.Url;
                SetStatus(res.Status);
            };
            qrTabPanel.Controls.AddRange(new Control[] { qrFrame, urlBox, resetBtn });

            // Transfers Tab
            transfersTabPanel = new Panel
            {
                Location = new Point(pad, tabPanelY),
                Size = new Size(innerW, tabPanelH),
                BackColor = Bg,
                Visible = showingTransfers
            };

            transferCard = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(innerW, S(68)),
                BackColor = Panel
            };
            transferCard.Paint += (_, e) => DrawPixelCard(e.Graphics, transferCard.ClientRectangle, Accent, shadow: Math.Max(2, S(3)));

            transferTitle = new Label
            {
                Text = "IDLE",
                Location = new Point(S(10), S(8)),
                Size = new Size(S(304), S(18)),
                ForeColor = Muted,
                BackColor = Bg,
                Font = smallFont
            };
            transferDetail = new Label
            {
                Text = "No active transfer.",
                Location = new Point(S(10), S(26)),
                Size = new Size(S(304), S(18)),
                ForeColor = Line,
                BackColor = Bg,
                Font = smallFont
            };
            transferTrack = new Panel
            {
                Location = new Point(S(10), S(48)),
                Size = new Size(S(304), S(10)),
                BackColor = Bg
            };
            transferTrack.Paint += (_, e) =>
            {
                using var p = new Pen(Line, 1);
                e.Graphics.DrawRectangle(p, 0, 0, transferTrack.Width - 1, transferTrack.Height - 1);
            };
            transferFill = new Panel
            {
                Location = new Point(1, 1),
                Size = new Size(0, Math.Max(2, transferTrack.Height - 2)),
                BackColor = Accent
            };
            transferTrack.Controls.Add(transferFill);
            transferCard.Controls.AddRange(new Control[] { transferTitle, transferDetail, transferTrack });

            historyList = new ListBox
            {
                Location = new Point(0, S(78)),
                Size = new Size(ctrlW, S(206)),
                BackColor = Panel,
                ForeColor = Line,
                BorderStyle = BorderStyle.FixedSingle,
                Font = smallFont,
                IntegralHeight = false
            };

            var outboxBtn = MakeButton("OUTBOX", active: false, smallFont, new Point(0, S(292)), new Size(S(158), S(32)));
            var receivedBtn = MakeButton("RECEIVED", active: false, smallFont, new Point(S(166), S(292)), new Size(S(158), S(32)));
            outboxBtn.Click += (_, _) => onOpenOutbox();
            receivedBtn.Click += (_, _) => onOpenReceived();

            transfersTabPanel.Controls.AddRange(new Control[] { transferCard, historyList, outboxBtn, receivedBtn });

            // Drop zone
            dropZone = new Label
            {
                Text = "DROP FILES TO STAGE FOR PHONE",
                Location = new Point(pad, S(438)),
                Size = new Size(ctrlW, S(42)),
                ForeColor = Muted,
                BackColor = Bg,
                Font = smallFont,
                AllowDrop = !IsExiting && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            };
            dropZone.Paint += (_, e) =>
            {
                using var bgBrush = new SolidBrush(Bg);
                e.Graphics.FillRectangle(bgBrush, dropZone.ClientRectangle);
                DrawPixelBorderOnly(e.Graphics, dropZone.ClientRectangle, Accent, thickness: 2);
                TextRenderer.DrawText(
                    e.Graphics,
                    dropZone.Text,
                    dropZone.Font,
                    dropZone.ClientRectangle,
                    dropZone.ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
            dropZone.DragEnter += (_, e) =>
            {
                if (IsExiting) return;
                if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                {
                    e.Effect = DragDropEffects.Copy;
                    dropZone.ForeColor = Accent;
                    dropZone.Invalidate();
                }
            };
            dropZone.DragLeave += (_, _) =>
            {
                if (IsExiting) return;
                dropZone.ForeColor = Muted;
                dropZone.Invalidate();
            };
            dropZone.DragDrop += (_, e) =>
            {
                if (IsExiting) return;
                dropZone.ForeColor = Muted;
                dropZone.Invalidate();
                if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
                SetStatus(onStageFiles(paths));
            };

            statusLbl = new Label
            {
                Text = statusLbl?.Text ?? "",
                Location = new Point(pad, S(484)),
                Size = new Size(ctrlW, S(18)),
                ForeColor = Accent,
                BackColor = Bg,
                Font = smallFont,
                Visible = !string.IsNullOrEmpty(statusLbl?.Text)
            };

            Controls.AddRange(new Control[]
            {
                header, tabQrBtn, tabTransfersBtn, qrTabPanel, transfersTabPanel, dropZone, statusLbl
            });

            ResumeLayout(performLayout: true);
        }

        void SwitchTab(bool showTransfers)
        {
            showingTransfers = showTransfers;
            qrTabPanel.Visible = !showTransfers;
            transfersTabPanel.Visible = showTransfers;
            StyleButton(tabQrBtn, !showTransfers);
            StyleButton(tabTransfersBtn, showTransfers);
        }

        public void SetHistory(IReadOnlyList<TransferHistoryEntry> entries)
        {
            if (IsDisposed || IsExiting) return;
            latestHistory = entries.ToArray();
            historyList.BeginUpdate();
            historyList.Items.Clear();
            foreach (var entry in latestHistory)
                historyList.Items.Add($"[{entry.Time}] {entry.Direction} {entry.FileName} — {entry.Status}");
            if (latestHistory.Length == 0)
                historyList.Items.Add("No transfers recorded yet.");
            historyList.EndUpdate();
        }

        public void SetTransferState(TransferViewState? state)
        {
            if (IsDisposed || IsExiting) return;
            activeTransfer = state;

            if (state is null)
            {
                transferTitle.ForeColor = Muted;
                transferFill.Width = 0;
                transferTitle.Text = "IDLE";
                transferDetail.Text = "No active transfer.";
                return;
            }

            Color c = state.IsError ? ErrColor : Accent;
            transferTitle.ForeColor = c;
            transferFill.BackColor = c;
            transferTitle.Text = state.Heading;
            transferDetail.Text = state.Detail;

            int innerWidth = Math.Max(0, transferTrack.Width - 2);
            transferFill.Width = state.Ratio.HasValue
                ? Math.Clamp((int)(state.Ratio.Value * innerWidth), 0, innerWidth)
                : innerWidth / 3;
            transferCard.Invalidate();
        }

        void SetStatus(string msg)
        {
            if (IsDisposed || IsExiting) return;
            statusLbl.Text = msg;
            statusLbl.Visible = true;
            ClientSize = new Size(S(BaseWidth), S(BaseHeight) + S(18));
        }

        static Button MakeButton(string text, bool active, Font font, Point location, Size size)
        {
            var btn = new Button
            {
                Text = text,
                Location = location,
                Size = size,
                Font = font,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 2;
            btn.FlatAppearance.BorderColor = Line;
            StyleButton(btn, active);
            return btn;
        }

        static void StyleButton(Button btn, bool active)
        {
            btn.BackColor = active ? Line : Bg;
            btn.ForeColor = active ? Bg : Line;
        }

        static Bitmap MakeQr(string text, int pixels)
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.L);
            using var qr = new QRCode(data);
            return qr.GetGraphic(Math.Max(1, pixels / Math.Max(1, data.ModuleMatrix.Count)), Line, Bg, drawQuietZones: true);
        }

        static void DrawPixelCard(Graphics g, Rectangle rect, Color border, int shadow)
        {
            g.SmoothingMode = SmoothingMode.None;
            int w = Math.Max(2, rect.Width - shadow);
            int h = Math.Max(2, rect.Height - shadow);

            if (shadow > 0)
            {
                using var sb = new SolidBrush(border);
                g.FillRectangle(sb, rect.X + shadow, rect.Y + shadow, w, h);
            }
            using var bgBrush = new SolidBrush(Bg);
            g.FillRectangle(bgBrush, rect.X, rect.Y, w, h);
            using var pen = new Pen(border, 2);
            g.DrawRectangle(pen, rect.X + 1, rect.Y + 1, w - 2, h - 2);
        }

        static void DrawPixelBorderOnly(Graphics g, Rectangle rect, Color border, int thickness)
        {
            g.SmoothingMode = SmoothingMode.None;
            using var pen = new Pen(border, thickness);
            g.DrawRectangle(pen, rect.X + thickness / 2, rect.Y + thickness / 2, rect.Width - thickness, rect.Height - thickness);
        }
    }

    sealed class PixelMenuRenderer : ToolStripProfessionalRenderer
    {
        static readonly TextFormatFlags ItemFlags =
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix;

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(Point.Empty, e.Item.Size);
            using var b = new SolidBrush(e.Item.Selected ? Line : Bg);
            e.Graphics.FillRectangle(b, rect);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            Color color = e.Item.Selected ? Bg : (e.Item.Enabled ? Line : Muted);
            var textRect = new Rectangle(
                e.TextRectangle.X + 4,
                e.TextRectangle.Y,
                Math.Max(0, e.TextRectangle.Width - 8),
                e.TextRectangle.Height);

            TextRenderer.DrawText(
                e.Graphics,
                e.Text,
                e.TextFont,
                textRect,
                color,
                ItemFlags);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var p = new Pen(Muted, 1);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var p = new Pen(Line, 2);
            var r = e.AffectedBounds;
            e.Graphics.DrawRectangle(p, 1, 1, Math.Max(0, r.Width - 2), Math.Max(0, r.Height - 2));
        }
    }

    sealed class PixelFontAssets : IDisposable
    {
        readonly PrivateCollectionHolder? privateFonts;
        readonly IntPtr gdiFontHandle;
        readonly FontFamily family;
        readonly Dictionary<float, Font> cache = new();

        PixelFontAssets(PrivateCollectionHolder? holder, IntPtr gdiHandle, FontFamily family)
        {
            privateFonts = holder;
            gdiFontHandle = gdiHandle;
            this.family = family;
        }

        public Font Header(float scale) => Get(scale > 1.05f ? 22f : 16f);
        public Font Body(float scale) => Get(scale > 1.05f ? 16f : 12f);
        public Font Small(float scale) => Get(scale > 1.05f ? 14f : 11f);

        Font Get(float px)
        {
            if (cache.TryGetValue(px, out var existing)) return existing;
            var created = new Font(family, px, FontStyle.Regular, GraphicsUnit.Pixel);
            cache[px] = created;
            return created;
        }

        public static PixelFontAssets Load()
        {
            try
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DePixelKlein.ttf");
                if (s is not null)
                {
                    byte[] data = new byte[s.Length];
                    s.ReadExactly(data);

                    IntPtr gdiHandle = IntPtr.Zero;
                    uint ignored = 0;
                    var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
                    try
                    {
                        gdiHandle = AddFontMemResourceEx(pinned.AddrOfPinnedObject(), (uint)data.Length, IntPtr.Zero, ref ignored);
                    }
                    finally
                    {
                        pinned.Free();
                    }

                    var holder = new PrivateCollectionHolder(data);
                    if (holder.Collection.Families.Length > 0)
                        return new PixelFontAssets(holder, gdiHandle, holder.Collection.Families[0]);

                    if (gdiHandle != IntPtr.Zero)
                        RemoveFontMemResourceEx(gdiHandle);
                }
            }
            catch { }

            return new PixelFontAssets(null, IntPtr.Zero, new FontFamily("Consolas"));
        }

        public void Dispose()
        {
            foreach (var f in cache.Values) f.Dispose();
            cache.Clear();
            privateFonts?.Dispose();
            if (gdiFontHandle != IntPtr.Zero)
                RemoveFontMemResourceEx(gdiFontHandle);
        }

        [DllImport("gdi32.dll")]
        static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, ref uint pcFonts);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool RemoveFontMemResourceEx(IntPtr fhFont);

        sealed class PrivateCollectionHolder : IDisposable
        {
            readonly IntPtr mem;
            public PrivateFontCollection Collection { get; } = new();

            public PrivateCollectionHolder(byte[] fontBytes)
            {
                mem = Marshal.AllocCoTaskMem(fontBytes.Length);
                Marshal.Copy(fontBytes, 0, mem, fontBytes.Length);
                Collection.AddMemoryFont(mem, fontBytes.Length);
            }

            public void Dispose()
            {
                Collection.Dispose();
                if (mem != IntPtr.Zero) Marshal.FreeCoTaskMem(mem);
            }
        }
    }
}