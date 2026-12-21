using AmdCoTuner.Ai;
using AmdCoTuner.Alerts;
using AmdCoTuner.Persistence;
using AmdCoTuner.Stress;
using AmdCoTuner.Svc;
using AmdCoTuner.Tuning;
using System.Text;
using ZenStates.Core;
using ZenStates.Core.Hardware;

namespace AmdCoTuner;

public sealed class MainForm : Form
{
    private CpuService _svc = null!;
    private CoController _co = null!;
    private Telemetry _telemetry = null!;
    private PboController _pbo = null!;
    private AutoTuner _tuner = null!;

    private readonly System.Windows.Forms.Timer _monitorTimer = new() { Interval = 1000 };
    private CancellationTokenSource? _cts;
    private volatile bool _telemetryBusy;

    // 状态栏
    private Label _lblCpu = null!, _lblBclk = null!, _lblPower = null!, _lblVid = null!;

    // CO 表格
    private DataGridView _coGrid = null!;
    private DataGridView _monGrid = null!;
    private NumericUpDown _numAllCore = null!;

    // 自动调教
    private NumericUpDown _numStartCo = null!, _numStep = null!, _numSeconds = null!;
    private CheckBox _chkBkt = null!, _chkVt3 = null!, _chkSvt = null!;

    // 压测
    private NumericUpDown _numStressSeconds = null!, _numStressCore = null!;
    private RadioButton _rbAllCore = null!, _rbSingleCore = null!;
    private CheckBox _chkBkt2 = null!, _chkVt3_2 = null!, _chkSvt2 = null!;

    // PBO / 外频
    private NumericUpDown _numScalar = null!, _numFmax = null!, _numPpt = null!, _numTdc = null!, _numEdc = null!, _numBclk = null!;
    private Label _lblBclkState = null!;
    private Label _lblEclk = null!;
    private Label _lblOcMode = null!;

    // 曲线塑形
    private NumericUpDown[,] _shaperGrid = null!;
    private Label _lblShaperInfo = null!;

    private TextBox _logBox = null!;
    private Label _lblProgress = null!;
    private Button _btnStop = null!;

    private TelemetrySnapshot? _lastTele;

    // 告警
    private Label _lblSoc = null!, _lblAlert = null!;
    private readonly AlertSettings _alertSettings = AlertSettings.Load();
    private bool _isX3d;
    private readonly HashSet<string> _firedAlerts = new();
    private DateTime _lastWheaCheck = DateTime.UtcNow;
    private int _tickCounter;
    private NumericUpDown _numSocX3d = null!, _numSocNormal = null!, _numTempWarn = null!, _numStretchMhz = null!, _numCoAggr = null!;

    // 压测期间暂停监控（降低 SMU 干扰）
    private volatile bool _stressRunning;
    private CheckBox _chkPauseMonitor = null!;

    // 全自动无人值守（冻屏后自动恢复续跑，多次冻屏自动跳过体质差核心）
    private CheckBox _chkAutoPilot = null!;

    // AI 助手
    private readonly AiConfig _aiConfig = AiConfig.Load();
    private TextBox _txtAiBaseUrl = null!, _txtAiKey = null!, _txtAiModel = null!, _txtAiReply = null!;

    public MainForm()
    {
        Text = "AmdCoTuner — AMD 自动分核负压工具";
        Width = 1320;
        Height = 840;
        MinimumSize = new Size(1080, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9f);
        BackColor = CuteBg;

        BuildUi();
        WireEvents();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Log("正在初始化 SMU 访问层（需已安装 PawnIO 驱动，并以管理员运行）…");
        Task.Run(() =>
        {
            try
            {
                _svc = CpuService.Instance;
                _co = new CoController();
                _telemetry = new Telemetry(_co);
                _pbo = new PboController();
                _tuner = new AutoTuner(_co);
                _tuner.Log += Log;
                _tuner.OffsetsChanged += o => Ui(() => SetGridFromOffsets(_coGrid, o));
                _tuner.Completed += (o, ok) => Ui(() =>
                {
                    _lblProgress.Text = ok ? "调教完成" : "调教停止";
                    _cts = null;
                });

                Ui(() =>
                {
                    Log("✓ SMU 初始化成功：" + CpuService.Describe());
                    _lblCpu.Text = CpuService.Describe();
                    _isX3d = CpuService.Instance.Cpu.info.cpuName.Contains("X3D", StringComparison.OrdinalIgnoreCase);
                    BuildCoreGrids();
                    ReadCoToGrid();
                    ReadPboToUi();
                    ReadBclkToUi();
                    ReadShaperToUi();
                    _monitorTimer.Start();
                    CheckForRecovery();
                });
            }
            catch (Exception ex)
            {
                Ui(() =>
                {
                    Log("✗ 初始化失败：" + ex.Message);
                    MessageBox.Show("SMU 初始化失败：\n\n" + ex.Message +
                        "\n\n请确认：\n1. 已安装 PawnIO 驱动（pawnio.eu）\n2. 以管理员身份运行\n3. 主板未锁定 SMU 接口（A620/B840 及多数笔记本会锁）",
                        "AmdCoTuner", MessageBoxButtons.OK, MessageBoxIcon.Error);
                });
            }
        });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cts?.Cancel();
        _monitorTimer.Stop();
        // 正常退出标记为 idle（不清除最后稳定点）
        try { Journal.MarkClean(_co.ReadAll(), "正常退出"); } catch { }
        try { CpuService.Instance.Dispose(); } catch { }
        base.OnFormClosing(e);
    }

    // ============ UI 构建 ============

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 78));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 22));
        Controls.Add(root);

        // 顶部状态栏
        var statusBar = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 0), AutoScroll = false, WrapContents = false, BackColor = CutePanel };
        _lblCpu = MkLabel("初始化中…", bold: true);
        _lblBclk = MkLabel("BCLK: -");
        _lblEclk = MkLabel("eCLK: -");
        _lblPower = MkLabel("PPT/TDC/EDC: -");
        _lblVid = MkLabel("VID: -");
        _lblSoc = MkLabel("SOC: -");
        _lblAlert = MkLabel("");
        _lblAlert.ForeColor = Color.Firebrick;
        statusBar.Controls.Add(_lblCpu);
        statusBar.Controls.Add(_lblBclk);
        statusBar.Controls.Add(_lblEclk);
        statusBar.Controls.Add(_lblPower);
        statusBar.Controls.Add(_lblVid);
        statusBar.Controls.Add(_lblSoc);
        statusBar.Controls.Add(_lblAlert);
        root.Controls.Add(statusBar, 0, 0);

        // 标签页
        var tabs = new CuteTabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildCoTab());
        tabs.TabPages.Add(BuildMonitorTab());
        tabs.TabPages.Add(BuildStressTab());
        tabs.TabPages.Add(BuildPboTab());
        tabs.TabPages.Add(BuildShaperTab());
        tabs.TabPages.Add(BuildAiTab());
        tabs.TabPages.Add(BuildAlertTab());

        // 每个 tab 的圆形小头像
        tabs.SetTabIcon(0, LoadTabIcon("img-co.jpg"));
        tabs.SetTabIcon(1, LoadTabIcon("img-monitor.jpg"));
        tabs.SetTabIcon(2, LoadTabIcon("img-stress.jpg"));
        tabs.SetTabIcon(3, LoadTabIcon("img-pbo.jpg"));
        tabs.SetTabIcon(4, LoadTabIcon("img-shaper.jpg"));
        tabs.SetTabIcon(5, LoadTabIcon("img-ai.jpg"));
        tabs.SetTabIcon(6, LoadTabIcon("img-monitor.jpg"));

        root.Controls.Add(tabs, 0, 1);

        // 底部日志
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _lblProgress = MkLabel("就绪", bold: false);
        _lblProgress.Dock = DockStyle.Fill;
        _lblProgress.TextAlign = ContentAlignment.MiddleLeft;
        _lblProgress.Padding = new Padding(8, 0, 0, 0);
        bottom.Controls.Add(_lblProgress, 0, 0);
        _logBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = CuteLogBg,
            ForeColor = CuteLogFg,
            Font = new Font("Consolas", 9f),
            BorderStyle = BorderStyle.None,
        };
        bottom.Controls.Add(_logBox, 0, 1);
        root.Controls.Add(bottom, 0, 2);
    }

    // ===== 可爱风配色 =====
    private static readonly Color CuteBg = Color.FromArgb(255, 245, 248);        // 主背景 浅樱粉
    private static readonly Color CutePanel = Color.FromArgb(255, 240, 245);     // 面板
    private static readonly Color CuteAccent = Color.FromArgb(255, 138, 169);    // 粉色主色
    private static readonly Color CuteAccentDark = Color.FromArgb(242, 110, 148);// 深粉
    private static readonly Color CuteDark = Color.FromArgb(96, 62, 76);         // 深粉棕文字
    private static readonly Color CuteLogBg = Color.FromArgb(46, 40, 50);        // 日志深底
    private static readonly Color CuteLogFg = Color.FromArgb(244, 220, 232);     // 日志浅粉字

    /// <summary>每个标签页顶部的可爱配图插图（等比缩放，不裁剪）。</summary>
    private static PictureBox MakeBanner(string file, int height = 168)
    {
        var pb = new PictureBox
        {
            Width = 900,
            Height = height,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = CuteBg,
            Margin = new Padding(0, 0, 0, 4),
        };
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Resources", file);
            if (File.Exists(path)) pb.Image = Image.FromFile(path);
        }
        catch { /* 图片缺失不影响功能 */ }
        return pb;
    }

    /// <summary>把可爱配图以 Cover 方式（等比缩放 + 居中裁剪）铺满整个控件。</summary>
    private static void SetCover(Control c, string file)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Resources", file);
            if (!File.Exists(path)) return;
            var img = Image.FromFile(path);
            switch (c)
            {
                case CoverFlowLayoutPanel cf: cf.CoverImage = img; break;
                case CoverPanel cp: cp.CoverImage = img; break;
            }
        }
        catch { /* 图片缺失不影响功能 */ }
    }

    /// <summary>加载 tab 头的圆形小头像（按宽度等比缩放，取顶部脸部区域）。</summary>
    private static Image? LoadTabIcon(string file)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Resources", file);
            if (!File.Exists(path)) return null;
            using var src = Image.FromFile(path);
            const int size = 42;
            double scale = size / (double)src.Width;
            int nh = Math.Max(size, (int)(src.Height * scale));
            var scaled = new Bitmap(src, size, nh);
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(scaled, 0, 0, size, size);
            }
            scaled.Dispose();
            return bmp;
        }
        catch { return null; }
    }

    private static Label MkLabel(string text, bool bold = false)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            Margin = new Padding(0, 6, 18, 0),
            ForeColor = CuteDark,
            BackColor = Color.Transparent,
            Font = bold ? new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold) : new Font("Microsoft YaHei UI", 9f),
        };
    }

    private static Button MkButton(string text, EventHandler onClick, int w = 0)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(12, 5, 12, 5),
            FlatStyle = FlatStyle.Flat,
            BackColor = CuteAccent,
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderSize = 0;
        if (w > 0) { b.AutoSize = false; b.Width = w; }
        b.Click += onClick;
        return b;
    }

    private static Label SectionTitle(string text)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = CuteDark,
            BackColor = Color.Transparent,
            Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
            Margin = new Padding(0, 12, 0, 4),
        };
    }

    private TabPage BuildCoTab()
    {
        var page = new TabPage("🎛️ CO 调教") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-co.jpg"));
        p.Controls.Add(SectionTitle("逐核 Curve Optimizer（负压为负值，每档约 3mV）"));

        var gridPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _coGrid = new DataGridView
        {
            Width = 320,
            Height = 340,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.CellSelect,
            EditMode = DataGridViewEditMode.EditOnEnter,
        };
        _coGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "核心", Width = 70, ReadOnly = true });
        _coGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "CCD", Width = 60, ReadOnly = true });
        _coGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "CO 值", Width = 120 });
        gridPanel.Controls.Add(_coGrid);

        var coBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12, 0, 0, 0) };
        coBtns.Controls.Add(SectionTitle("操作"));
        coBtns.Controls.Add(MkButton("读取当前 CO", (s, e) => ReadCoToGrid()));
        coBtns.Controls.Add(MkButton("应用 CO 到 SMU", (s, e) => ApplyCoFromGrid()));
        coBtns.Controls.Add(new Label { Text = "全部核心设为：", AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 10, 0, 0) });
        _numAllCore = new NumericUpDown { Minimum = -50, Maximum = 50, Value = -20, Width = 90 };
        coBtns.Controls.Add(_numAllCore);
        coBtns.Controls.Add(MkButton("应用该值到全部核心", (s, e) => ApplyAllCore(_numAllCore.Value)));
        coBtns.Controls.Add(MkButton("保存配置档…", (s, e) => SaveProfile()));
        coBtns.Controls.Add(MkButton("加载配置档…", (s, e) => LoadProfile()));
        gridPanel.Controls.Add(coBtns);
        p.Controls.Add(gridPanel);

        p.Controls.Add(SectionTitle("自动调教（全核回退 / 逐核精细）"));
        var autoRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        autoRow.Controls.Add(MkLabel("起始 CO"));
        _numStartCo = new NumericUpDown { Minimum = -50, Maximum = 0, Value = -20, Width = 70 };
        autoRow.Controls.Add(_numStartCo);
        autoRow.Controls.Add(MkLabel("回退步长"));
        _numStep = new NumericUpDown { Minimum = 1, Maximum = 10, Value = 2, Width = 60 };
        autoRow.Controls.Add(_numStep);
        autoRow.Controls.Add(MkLabel("每轮秒数"));
        _numSeconds = new NumericUpDown { Minimum = 15, Maximum = 600, Value = 60, Width = 70 };
        autoRow.Controls.Add(_numSeconds);
        _chkBkt = new CheckBox { Text = "BKT", Checked = true, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(18, 6, 0, 0) };
        _chkVt3 = new CheckBox { Text = "VT3", Checked = true, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(6, 6, 0, 0) };
        _chkSvt = new CheckBox { Text = "SVT", Checked = false, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(6, 6, 0, 0) };
        autoRow.Controls.Add(_chkBkt);
        autoRow.Controls.Add(_chkVt3);
        autoRow.Controls.Add(_chkSvt);
        p.Controls.Add(autoRow);

        var autoBtns = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        autoBtns.Controls.Add(MkButton("开始全核自动负压", (s, e) => StartAutoTune(perCore: false)));
        autoBtns.Controls.Add(MkButton("开始逐核精细调教", (s, e) => StartAutoTune(perCore: true)));
        _btnStop = MkButton("■ 停止", (s, e) => StopWork());
        _btnStop.Enabled = false;
        autoBtns.Controls.Add(_btnStop);
        p.Controls.Add(autoBtns);

        _chkAutoPilot = new CheckBox
        {
            Text = "全自动无人值守：冻屏后自动恢复续跑，某核多次冻屏则自动跳过（标记体质较差）",
            Checked = false,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 6, 0, 0),
        };
        p.Controls.Add(_chkAutoPilot);

        p.Controls.Add(new Label
        {
            Text = "提示：压测中系统可能硬冻屏（黑屏/无响应，需长按电源键强制重启）。重启后本工具会自动识别并提示回滚到稳定配置。",
            AutoSize = false,
            Width = 700,
            ForeColor = Color.Firebrick,
            Margin = new Padding(0, 12, 0, 0),
        });

        page.Controls.Add(p);
        return page;
    }

    private TabPage BuildMonitorTab()
    {
        var page = new TabPage("📊 实时监控") { Padding = new Padding(10), BackColor = CuteBg };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = CuteBg };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 176));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var banner = MakeBanner("img-monitor.jpg", 172);
        banner.Dock = DockStyle.Fill;
        layout.Controls.Add(banner, 0, 0);

        _monGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            ReadOnly = true,
            RowHeadersVisible = false,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
        };
        _monGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "核心", Width = 70 });
        _monGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "频率 MHz", Width = 110 });
        _monGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "有效 MHz", Width = 110 });
        _monGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "电压 V", Width = 90 });
        _monGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "CO", Width = 70 });
        layout.Controls.Add(_monGrid, 0, 1);
        page.Controls.Add(layout);
        return page;
    }

    private TabPage BuildStressTab()
    {
        var page = new TabPage("🧪 稳定性测试") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-stress.jpg"));
        p.Controls.Add(SectionTitle("y-cruncher 压测（BKT / VT3 / SVT）"));

        var algoRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        _chkBkt2 = new CheckBox { Text = "BKT", Checked = true, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 6, 0, 0) };
        _chkVt3_2 = new CheckBox { Text = "VT3", Checked = true, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(10, 6, 0, 0) };
        _chkSvt2 = new CheckBox { Text = "SVT", Checked = false, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(10, 6, 0, 0) };
        algoRow.Controls.Add(_chkBkt2);
        algoRow.Controls.Add(_chkVt3_2);
        algoRow.Controls.Add(_chkSvt2);
        algoRow.Controls.Add(MkLabel("每轮秒数"));
        _numStressSeconds = new NumericUpDown { Minimum = 10, Maximum = 3600, Value = 60, Width = 70 };
        algoRow.Controls.Add(_numStressSeconds);
        p.Controls.Add(algoRow);

        var scopeRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        _rbAllCore = new RadioButton { Text = "全部核心", Checked = true, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 6, 0, 0) };
        _rbSingleCore = new RadioButton { Text = "单个物理核心", AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(16, 6, 0, 0) };
        _numStressCore = new NumericUpDown { Minimum = 0, Maximum = 31, Value = 0, Width = 60 };
        scopeRow.Controls.Add(_rbAllCore);
        scopeRow.Controls.Add(_rbSingleCore);
        scopeRow.Controls.Add(_numStressCore);
        p.Controls.Add(scopeRow);

        var btnRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        var btnDetect = MkButton("检测 y-cruncher", (s, e) =>
        {
            try { Log("y-cruncher 路径：" + YCruncherRunner.FindExe()); }
            catch (Exception ex) { Log("✗ " + ex.Message); }
        });
        btnRow.Controls.Add(btnDetect);
        btnRow.Controls.Add(MkButton("开始压测", (s, e) => StartManualStress()));
        p.Controls.Add(btnRow);

        _chkPauseMonitor = new CheckBox
        {
            Text = "压测期间自动暂停实时监控（降低对 SMU 的干扰，压测结果更干净）",
            Checked = true,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 6, 0, 0),
        };
        p.Controls.Add(_chkPauseMonitor);
        p.Controls.Add(new Label
        {
            Text = "注：暂停期间实时监控与 SOC/温度告警也会一并暂停（压测中 SOC 电压一般不会突变，可忽略）。",
            AutoSize = false, Width = 720, ForeColor = Color.DimGray, Margin = new Padding(0, 2, 0, 0),
        });

        p.Controls.Add(new Label
        {
            Text = "压测会让 CPU 满载并产生高温，系统可能冻屏；请先保存工作。",
            AutoSize = false, Width = 700, ForeColor = Color.Firebrick, Margin = new Padding(0, 10, 0, 0),
        });

        page.Controls.Add(p);
        return page;
    }

    private TabPage BuildPboTab()
    {
        var page = new TabPage("⚡ PBO / 外频") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-pbo.jpg"));
        p.Controls.Add(SectionTitle("PBO 参数"));
        _lblOcMode = new Label { Text = "OC Mode：-", AutoSize = true, ForeColor = Color.DimGray };
        p.Controls.Add(_lblOcMode);
        var pboRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        pboRow.Controls.Add(MkLabel("PBO Scalar"));
        _numScalar = new NumericUpDown { Minimum = 1, Maximum = 10, Value = 1, Width = 60 };
        pboRow.Controls.Add(_numScalar);
        pboRow.Controls.Add(MkLabel("FMax (MHz)"));
        _numFmax = new NumericUpDown { Minimum = 0, Maximum = 10000, Value = 0, Width = 90 };
        pboRow.Controls.Add(_numFmax);
        pboRow.Controls.Add(MkLabel("PPT (W)"));
        _numPpt = new NumericUpDown { Minimum = 0, Maximum = 1000, Value = 0, Width = 80 };
        pboRow.Controls.Add(_numPpt);
        pboRow.Controls.Add(MkLabel("TDC (A)"));
        _numTdc = new NumericUpDown { Minimum = 0, Maximum = 500, Value = 0, Width = 70 };
        pboRow.Controls.Add(_numTdc);
        pboRow.Controls.Add(MkLabel("EDC (A)"));
        _numEdc = new NumericUpDown { Minimum = 0, Maximum = 500, Value = 0, Width = 70 };
        pboRow.Controls.Add(_numEdc);
        p.Controls.Add(pboRow);
        p.Controls.Add(MkButton("应用 PBO 参数", (s, e) => ApplyPbo()));

        p.Controls.Add(SectionTitle("外频 BCLK / eCLK（超外频）"));
        _lblBclkState = new Label { Text = "当前 BCLK：-", AutoSize = true };
        p.Controls.Add(_lblBclkState);
        var bclkRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        bclkRow.Controls.Add(MkLabel("设置 BCLK (MHz)"));
        _numBclk = new NumericUpDown { Minimum = 96, Maximum = 151, DecimalPlaces = 2, Increment = 0.25m, Value = 100, Width = 90 };
        bclkRow.Controls.Add(_numBclk);
        bclkRow.Controls.Add(MkButton("应用 BCLK", (s, e) => ApplyBclk()));
        p.Controls.Add(bclkRow);
        p.Controls.Add(new Label
        {
            Text = "注意：BCLK 仅在内部时钟（CG1_PLL 来源）下可写；异步 eCLK 模式或外部时钟主板写入无效。修改外频会影响内存/PCIe，风险自负，改动后需重新压测。",
            AutoSize = false, Width = 720, ForeColor = Color.DimGray,
        });

        page.Controls.Add(p);
        return page;
    }

    private TabPage BuildShaperTab()
    {
        var page = new TabPage("🎨 曲线塑形") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-shaper.jpg"));
        _lblShaperInfo = new Label { Text = "Curve Shaper 仅 Zen5（Ryzen 9000）支持。", AutoSize = true, ForeColor = Color.DimGray };
        p.Controls.Add(_lblShaperInfo);

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, RowCount = 6, Padding = new Padding(0, 8, 0, 0) };
        string[] temps = { "", "低温", "中温", "高温" };
        string[] tiers = { "最低频", "低频", "中频", "高频", "最高频" };
        for (int c = 0; c < 4; c++)
            grid.Controls.Add(new Label { Text = temps[c], AutoSize = true, TextAlign = ContentAlignment.MiddleCenter, Width = 90, Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold) }, c, 0);
        _shaperGrid = new NumericUpDown[5, 3];
        for (int r = 0; r < 5; r++)
        {
            grid.Controls.Add(new Label { Text = tiers[r], AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Width = 90 }, 0, r + 1);
            for (int c = 0; c < 3; c++)
            {
                var n = new NumericUpDown { Minimum = -30, Maximum = 30, Value = 0, Width = 80 };
                _shaperGrid[r, c] = n;
                grid.Controls.Add(n, c + 1, r + 1);
            }
        }
        p.Controls.Add(grid);

        var btnRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        btnRow.Controls.Add(MkButton("读取 Curve Shaper", (s, e) => ReadShaperToUi()));
        btnRow.Controls.Add(MkButton("应用 Curve Shaper", (s, e) => ApplyShaper()));
        p.Controls.Add(btnRow);

        page.Controls.Add(p);
        return page;
    }

    private TabPage BuildAiTab()
    {
        var page = new TabPage("🤖 AI 助手") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-ai.jpg"));
        p.Controls.Add(SectionTitle("AI 调教助手（OpenAI 兼容接口：Ollama / DeepSeek / OpenAI / vLLM）"));

        var cfgRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        cfgRow.Controls.Add(MkLabel("Base URL"));
        _txtAiBaseUrl = new TextBox { Width = 250, Text = _aiConfig.BaseUrl };
        cfgRow.Controls.Add(_txtAiBaseUrl);
        cfgRow.Controls.Add(MkLabel("API Key"));
        _txtAiKey = new TextBox { Width = 190, Text = _aiConfig.ApiKey, UseSystemPasswordChar = true };
        cfgRow.Controls.Add(_txtAiKey);
        cfgRow.Controls.Add(MkLabel("Model"));
        _txtAiModel = new TextBox { Width = 130, Text = _aiConfig.Model };
        cfgRow.Controls.Add(_txtAiModel);
        p.Controls.Add(cfgRow);

        var btnRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        btnRow.Controls.Add(MkButton("保存配置", (s, e) => SaveAiConfig()));
        btnRow.Controls.Add(MkButton("测试连接", (s, e) => TestAiConnection()));
        btnRow.Controls.Add(MkButton("分析当前状态并给建议", (s, e) => AskAi()));
        p.Controls.Add(btnRow);

        p.Controls.Add(SectionTitle("AI 建议"));
        _txtAiReply = new TextBox
        {
            Width = 920,
            Height = 430,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Microsoft YaHei UI", 10f),
        };
        p.Controls.Add(_txtAiReply);

        p.Controls.Add(new Label
        {
            Text = "提示：AI 只给出建议，不会自动写 SMU，请人工确认后到「CO 调教 / PBO」页手动应用。本地模型可用 Ollama（默认 http://localhost:11434/v1）。",
            AutoSize = false, Width = 900, ForeColor = Color.DimGray, Margin = new Padding(0, 8, 0, 0),
        });

        page.Controls.Add(p);
        return page;
    }

    private void SaveAiConfig()
    {
        _aiConfig.BaseUrl = _txtAiBaseUrl.Text.Trim();
        _aiConfig.ApiKey = _txtAiKey.Text.Trim();
        _aiConfig.Model = _txtAiModel.Text.Trim();
        _aiConfig.Save();
        Log("✓ AI 配置已保存");
    }

    private void TestAiConnection()
    {
        SaveAiConfig();
        var cfg = new AiConfig { BaseUrl = _aiConfig.BaseUrl, ApiKey = _aiConfig.ApiKey, Model = _aiConfig.Model };
        Log("正在测试 AI 连接…");
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await AiAdvisor.AskAsync(cfg, "你是一个助手。", "请只回复两个字：正常", CancellationToken.None);
                bool ok = !reply.StartsWith("AI 调用失败") && !reply.StartsWith("AI 响应解析失败");
                Log(ok ? "✓ AI 连接正常，回复：" + reply.Trim() : "✗ " + reply);
            }
            catch (Exception ex)
            {
                Log("✗ AI 连接测试异常：" + ex.Message);
            }
        });
    }

    private void AskAi()
    {
        if (_co == null) { MessageBox.Show("SMU 尚未初始化完成。"); return; }
        SaveAiConfig();
        var cfg = new AiConfig { BaseUrl = _aiConfig.BaseUrl, ApiKey = _aiConfig.ApiKey, Model = _aiConfig.Model };
        string ctx = BuildAiContext();
        _txtAiReply.Text = "正在请求 AI，请稍候…";
        _ = Task.Run(async () =>
        {
            try
            {
                var reply = await AiAdvisor.AskAsync(cfg, AiAdvisor.SystemPrompt, ctx, CancellationToken.None);
                Ui(() => _txtAiReply.Text = reply);
            }
            catch (Exception ex)
            {
                Ui(() => _txtAiReply.Text = "AI 请求失败：" + ex.Message);
            }
        });
    }

    private string BuildAiContext()
    {
        var sb = new StringBuilder();
        try { sb.AppendLine("【CPU】" + CpuService.Describe()); } catch { }

        if (_co != null)
        {
            try { sb.AppendLine("【当前逐核 CO】" + string.Join(", ", _co.ReadAll())); } catch { }
        }

        if (_lastTele != null)
        {
            var t = _lastTele;
            sb.AppendLine("【温度】CPU " + (t.CpuTemp.HasValue ? t.CpuTemp.Value.ToString("0.0") + "°C" : "-"));
            sb.AppendLine("【功率】PPT " + (t.PptCurrent?.ToString("0") ?? "-") + "/" + t.PptLimit + "W，TDC " + (t.TdcCurrent?.ToString("0") ?? "-") + "/" + t.TdcLimit + "A，EDC " + (t.EdcCurrent?.ToString("0") ?? "-") + "/" + t.EdcLimit + "A");
            sb.AppendLine("【电压】VID " + (t.CpuVid.HasValue ? t.CpuVid.Value.ToString("0.000") + "V" : "-"));
            sb.AppendLine("【频率 MHz】" + string.Join(", ", t.CoreFreq.Select(f => f > 0 ? f.ToString("0") : "-")));
            sb.AppendLine("【有效频率 MHz】" + string.Join(", ", t.CoreEffFreq.Select(f => f > 0 ? f.ToString("0") : "-")));
            sb.AppendLine("【BCLK】" + (t.BclkCpu.HasValue ? t.BclkCpu.Value.ToString("0.00") + " MHz" : "-") + "，" + t.EclkMode);
            double socLimit = _isX3d ? _alertSettings.SocLimitX3d : _alertSettings.SocLimitNormal;
            sb.AppendLine("【SOC 电压】" + (t.SocVoltage > 0 ? t.SocVoltage.Value.ToString("0.000") + "V（安全上限 " + socLimit.ToString("0.000") + "V）" : "-"));
        }

        if (_pbo != null)
        {
            try { sb.AppendLine("【PBO】Scalar " + _pbo.GetPboScalar() + "，FMax " + _pbo.GetFMax() + " MHz，OC Mode " + (_pbo.GetOcMode() ? "开" : "关")); } catch { }
        }

        // 时钟拉伸信号（欠压不稳）
        if (_lastTele != null)
        {
            var t = _lastTele;
            int n = Math.Min(t.CoreFreq.Length, t.CoreEffFreq.Length);
            var stretched = new List<string>();
            for (int i = 0; i < n; i++)
            {
                double f = t.CoreFreq[i], eff = t.CoreEffFreq[i];
                if (f > _alertSettings.StretchMinFreq && eff > 0 && f - eff > _alertSettings.StretchMhz)
                    stretched.Add($"核心 {i}（{f:0}/{eff:0}MHz，差 {f - eff:0}）");
            }
            sb.AppendLine(stretched.Count > 0
                ? "【时钟拉伸（欠压不稳信号）】" + string.Join("；", stretched)
                : "【时钟拉伸】未检测到明显拉伸");
        }

        // 当前健康告警
        if (_lastTele != null)
        {
            var alerts = HealthMonitor.Evaluate(_lastTele, _lastTele.CoOffsets, _isX3d, _alertSettings);
            sb.AppendLine(alerts.Count > 0
                ? "【当前告警】" + string.Join(" | ", alerts.Select(a => a.Message))
                : "【当前告警】无");
        }

        string log = _logBox.Text;
        if (log.Length > 2000) log = log[^2000..];
        sb.AppendLine("【最近调教日志】");
        sb.AppendLine(log);
        sb.AppendLine();
        sb.AppendLine("请基于以上实时数据与历史，给出下一步调参建议（具体到核心与数值）。");
        return sb.ToString();
    }

    private TabPage BuildAlertTab()
    {
        var page = new TabPage("🔔 告警设置") { Padding = new Padding(10), BackColor = CuteBg };
        var p = new CoverFlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = CuteBg };

        p.Controls.Add(MakeBanner("img-monitor.jpg"));
        p.Controls.Add(SectionTitle("自动告警阈值（保存后立即生效）"));

        var row1 = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        row1.Controls.Add(MkLabel("SOC 上限 · X3D (V)"));
        _numSocX3d = new NumericUpDown { Minimum = 1.00m, Maximum = 1.50m, DecimalPlaces = 3, Increment = 0.005m, Value = (decimal)_alertSettings.SocLimitX3d, Width = 80 };
        row1.Controls.Add(_numSocX3d);
        row1.Controls.Add(MkLabel("SOC 上限 · 非 X3D (V)"));
        _numSocNormal = new NumericUpDown { Minimum = 1.00m, Maximum = 1.50m, DecimalPlaces = 3, Increment = 0.005m, Value = (decimal)_alertSettings.SocLimitNormal, Width = 80 };
        row1.Controls.Add(_numSocNormal);
        p.Controls.Add(row1);

        var row2 = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        row2.Controls.Add(MkLabel("温度告警 (°C)"));
        _numTempWarn = new NumericUpDown { Minimum = 60, Maximum = 110, Value = (decimal)_alertSettings.TempWarning, Width = 80 };
        row2.Controls.Add(_numTempWarn);
        row2.Controls.Add(MkLabel("时钟拉伸阈值 (MHz)"));
        _numStretchMhz = new NumericUpDown { Minimum = 50, Maximum = 1000, Value = (decimal)_alertSettings.StretchMhz, Width = 90 };
        row2.Controls.Add(_numStretchMhz);
        row2.Controls.Add(MkLabel("CO 过激进阈值"));
        _numCoAggr = new NumericUpDown { Minimum = -50, Maximum = -10, Value = _alertSettings.CoAggressiveThreshold, Width = 80 };
        row2.Controls.Add(_numCoAggr);
        p.Controls.Add(row2);

        var btnRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        btnRow.Controls.Add(MkButton("保存阈值", (s, e) => SaveAlertSettings()));
        btnRow.Controls.Add(MkButton("恢复默认", (s, e) => ResetAlertSettings()));
        p.Controls.Add(btnRow);

        p.Controls.Add(new Label
        {
            Text = "说明：SOC 超限 / 温度过高会弹窗告警；时钟拉伸与 WHEA 硬件错误会写入日志并在状态栏提示。时钟拉伸是「欠压不稳」的典型信号（负载下频率远高于有效频率）。",
            AutoSize = false, Width = 720, ForeColor = Color.DimGray, Margin = new Padding(0, 10, 0, 0),
        });

        page.Controls.Add(p);
        return page;
    }

    private void SaveAlertSettings()
    {
        _alertSettings.SocLimitX3d = (double)_numSocX3d.Value;
        _alertSettings.SocLimitNormal = (double)_numSocNormal.Value;
        _alertSettings.TempWarning = (double)_numTempWarn.Value;
        _alertSettings.StretchMhz = (double)_numStretchMhz.Value;
        _alertSettings.CoAggressiveThreshold = (int)_numCoAggr.Value;
        _alertSettings.Save();
        Log($"✓ 告警阈值已保存：SOC(X3D) {_alertSettings.SocLimitX3d:0.000}V / SOC {_alertSettings.SocLimitNormal:0.000}V / 温度 {_alertSettings.TempWarning:0}°C / 拉伸 {_alertSettings.StretchMhz:0}MHz / CO {_alertSettings.CoAggressiveThreshold}");
    }

    private void ResetAlertSettings()
    {
        var def = new AlertSettings();
        _numSocX3d.Value = (decimal)def.SocLimitX3d;
        _numSocNormal.Value = (decimal)def.SocLimitNormal;
        _numTempWarn.Value = (decimal)def.TempWarning;
        _numStretchMhz.Value = (decimal)def.StretchMhz;
        _numCoAggr.Value = def.CoAggressiveThreshold;
        Log("已恢复默认阈值（需点「保存阈值」才落盘）。");
    }

    private void WireEvents()
    {
        _monitorTimer.Tick += (s, e) => RefreshTelemetryAsync();
    }

    // ============ 事件处理 ============

    private void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
    }

    private void Log(string msg)
    {
        Ui(() =>
        {
            _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        });
    }

    private void BuildCoreGrids()
    {
        int n = _co.PhysicalCoreCount;
        _coGrid.Rows.Clear();
        _monGrid.Rows.Clear();
        for (int i = 0; i < n; i++)
        {
            var (ccd, _) = _co.MapIndex(_co.OsToSlot(i));
            _coGrid.Rows.Add(i, ccd, 0);
            _monGrid.Rows.Add(i, "-", "-", "-", "-");
        }
        _numStressCore.Maximum = Math.Max(0, n - 1);
    }

    private void SetGridFromOffsets(DataGridView grid, IReadOnlyList<int> offsets)
    {
        if (grid == _coGrid)
        {
            for (int i = 0; i < grid.Rows.Count && i < offsets.Count; i++)
                grid.Rows[i].Cells[2].Value = offsets[i].ToString();
        }
        else
        {
            for (int i = 0; i < grid.Rows.Count && i < offsets.Count; i++)
                grid.Rows[i].Cells[4].Value = offsets[i].ToString();
        }
    }

    private void ReadCoToGrid()
    {
        if (_co == null) return;
        var offsets = _co.ReadAll();
        SetGridFromOffsets(_coGrid, offsets);
        SetGridFromOffsets(_monGrid, offsets);
        Log("已读取当前 CO：" + string.Join(", ", offsets));
    }

    private bool TryReadOffsetsFromGrid(out List<int> offsets)
    {
        offsets = new List<int>();
        foreach (DataGridViewRow row in _coGrid.Rows)
        {
            if (row.Cells[2].Value == null || !int.TryParse(row.Cells[2].Value.ToString(), out int v))
            {
                MessageBox.Show("核心 " + row.Cells[0].Value + " 的 CO 值无效，请输入整数。", "AmdCoTuner");
                return false;
            }
            if (v is < -50 or > 50) { MessageBox.Show("CO 值范围应为 -50 ~ +50。", "AmdCoTuner"); return false; }
            offsets.Add(v);
        }
        return true;
    }

    private void ApplyCoFromGrid()
    {
        if (_co == null) return;
        if (!TryReadOffsetsFromGrid(out var offsets)) return;
        if (MessageBox.Show("确认把以下 CO 写入 SMU？\n" + string.Join(", ", offsets), "确认应用",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var co = _co;
        _lblProgress.Text = "正在写入 CO…";
        Task.Run(() =>
        {
            bool ok = co.SetAll(offsets);
            Ui(() =>
            {
                _lblProgress.Text = "就绪";
                Log(ok ? "✓ CO 已应用：" + string.Join(", ", offsets) : "✗ CO 应用失败（回读校验未通过）");
                if (ok) Journal.MarkClean(offsets, "手动应用");
            });
        });
    }

    private void ApplyAllCore(decimal value)
    {
        if (_co == null) return;
        int v = (int)value;
        var offsets = Enumerable.Repeat(v, _co.PhysicalCoreCount).ToList();
        var co = _co;
        _lblProgress.Text = "正在写入 CO…";
        Task.Run(() =>
        {
            bool ok = co.SetAll(offsets);
            Ui(() =>
            {
                _lblProgress.Text = "就绪";
                Log(ok ? $"✓ 全部核心已设为 {v}" : "✗ 应用失败");
                if (ok) { SetGridFromOffsets(_coGrid, offsets); Journal.MarkClean(offsets, $"全部设为 {v}"); }
            });
        });
    }

    private List<string> SelectedAlgorithms(CheckBox bkt, CheckBox vt3, CheckBox svt)
    {
        var a = new List<string>();
        if (bkt.Checked) a.Add("BKT");
        if (vt3.Checked) a.Add("VT3");
        if (svt.Checked) a.Add("SVT");
        return a;
    }

    private void StartAutoTune(bool perCore)
    {
        if (_co == null) return;
        var algos = SelectedAlgorithms(_chkBkt, _chkVt3, _chkSvt);
        if (algos.Count == 0) { MessageBox.Show("请至少选择一个测试项。"); return; }

        if (!ConfirmFreezeRisk()) return;

        var cfg = new TuningConfig
        {
            StartingCo = (int)_numStartCo.Value,
            StepOnError = (int)_numStep.Value,
            SecondsPerRound = (int)_numSeconds.Value,
            Algorithms = algos,
        };

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _btnStop.Enabled = true;
        _stressRunning = true;
        _lblProgress.Text = perCore ? "逐核精细调教进行中…" : "全核自动调教进行中…";

        Task.Run(() =>
        {
            try { if (perCore) _tuner.RunPerCore(cfg, token); else _tuner.RunAllCore(cfg, token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("调教异常：" + ex.Message); }
            finally { Ui(() => { _btnStop.Enabled = false; _cts = null; _stressRunning = false; }); }
        });
    }

    private void StartManualStress()
    {
        if (_co == null) return;
        var algos = SelectedAlgorithms(_chkBkt2, _chkVt3_2, _chkSvt2);
        if (algos.Count == 0) { MessageBox.Show("请至少选择一个测试项。"); return; }
        if (!ConfirmFreezeRisk()) return;

        int seconds = (int)_numStressSeconds.Value;
        List<int>? cores = null;
        if (_rbSingleCore.Checked)
        {
            int core = (int)_numStressCore.Value;
            int t = Math.Max(1, (int)CpuService.Instance.Cpu.info.topology.threadsPerCore);
            cores = Enumerable.Range(0, t).Select(k => core * t + k).ToList();
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _btnStop.Enabled = true;
        _stressRunning = true;
        _lblProgress.Text = "压测进行中…";

        Task.Run(() =>
        {
            try
            {
                var res = YCruncherRunner.Run(algos, seconds, cores, token, Log);
                Log(res.Passed ? "✓ 压测通过" : "✗ 压测失败" +
                    (res.FailedLogicalCores.Count > 0 ? "，报错逻辑核：" + string.Join(",", res.FailedLogicalCores) : "") +
                    (res.Crashed ? "（进程崩溃）" : ""));
                if (!string.IsNullOrEmpty(res.LogTail) && !res.Passed)
                    Log("日志尾部：\n" + res.LogTail);
            }
            catch (Exception ex) { Log("压测异常：" + ex.Message); }
            finally { Ui(() => { _btnStop.Enabled = false; _cts = null; _lblProgress.Text = "就绪"; _stressRunning = false; }); }
        });
    }

    private void StopWork()
    {
        _cts?.Cancel();
        _lblProgress.Text = "正在停止…";
    }

    private bool ConfirmFreezeRisk()
    {
        return MessageBox.Show(
            "⚠ 冻屏提醒\n\n压力测试会让 CPU 满载，若当前 CO 负压过激进，\n系统可能硬冻屏（黑屏/无响应，需长按电源键强制重启）。\n\n" +
            "本工具已持续把状态写入日志，重启后会自动提示回滚到稳定配置。\n\n确认开始？",
            "AmdCoTuner", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
    }

    private void ReadPboToUi()
    {
        if (_pbo == null) return;
        try { _numScalar.Value = Math.Clamp((decimal)_pbo.GetPboScalar(), _numScalar.Minimum, _numScalar.Maximum); } catch { }
        try { _numFmax.Value = Math.Clamp((decimal)_pbo.GetFMax(), _numFmax.Minimum, _numFmax.Maximum); } catch { }
        try
        {
            bool oc = _pbo.GetOcMode();
            _lblOcMode.Text = "OC Mode：" + (oc ? "已开启" : "关闭（FMax/功率限制写入可能被拒绝，应用时会自动开启）");
            _lblOcMode.ForeColor = oc ? Color.DarkGreen : Color.Firebrick;
        }
        catch { }
    }

    private void ApplyPbo()
    {
        if (_pbo == null) return;
        uint scalar = (uint)_numScalar.Value;
        uint fmax = (uint)_numFmax.Value;
        uint ppt = (uint)_numPpt.Value;
        uint tdc = (uint)_numTdc.Value;
        uint edc = (uint)_numEdc.Value;
        var pbo = _pbo;
        _lblProgress.Text = "正在应用 PBO…";
        Task.Run(() =>
        {
            bool ok = true;
            if (scalar >= 1) ok &= pbo.SetPboScalar(scalar);
            if (fmax > 0) ok &= pbo.SetFMax(fmax);
            if (ppt > 0) ok &= pbo.SetPptLimit(ppt);
            if (tdc > 0) ok &= pbo.SetTdcLimit(tdc);
            if (edc > 0) ok &= pbo.SetEdcLimit(edc);
            Ui(() =>
            {
                _lblProgress.Text = "就绪";
                Log(ok ? "✓ PBO 参数已应用" : "⚠ PBO 部分参数应用失败");
                ReadPboToUi();
            });
        });
    }

    private void ReadBclkToUi()
    {
        if (_pbo == null) return;
        try
        {
            var bclk = _pbo.GetBclk();
            _lblBclkState.Text = "当前 BCLK：" + (bclk.HasValue ? bclk.Value.ToString("0.00") + " MHz" : "不可用（外部时钟）");
            _lblEclk.Text = "eCLK：" + (CpuService.Instance.Cpu.bclk.GetEclkMode() == Bclk.EclkMode.ASYNC ? "异步" : "同步");
        }
        catch { }
    }

    private void ApplyBclk()
    {
        if (_pbo == null) return;
        double v = (double)_numBclk.Value;
        if (MessageBox.Show($"确认把 BCLK 设置为 {v:0.00} MHz？\n这将同时影响内存/PCIe 频率。", "确认",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        var pbo = _pbo;
        _lblProgress.Text = "正在设置 BCLK…";
        Task.Run(() =>
        {
            bool ok = pbo.SetBclk(v);
            string status = ok ? "" : pbo.BclkLastStatus;
            Ui(() =>
            {
                _lblProgress.Text = "就绪";
                Log(ok ? $"✓ BCLK 已设置 {v:0.00} MHz" : "✗ BCLK 设置失败：" + status);
                ReadBclkToUi();
            });
        });
    }

    private void ReadShaperToUi()
    {
        if (_pbo == null) return;
        if (!_pbo.IsCurveShaperSupported())
        {
            _lblShaperInfo.Text = "Curve Shaper 仅 Zen5（Ryzen 9000）支持，当前 CPU 不支持。";
            foreach (var n in _shaperGrid) n.Enabled = false;
            return;
        }
        _lblShaperInfo.Text = "Curve Shaper（5 频率段 × 3 温度段，范围 -30 ~ +30）";
        var grid = _pbo.ReadCurveShaper();
        for (int r = 0; r < 5; r++)
            for (int c = 0; c < 3; c++)
                _shaperGrid[r, c].Value = grid[r, c];
    }

    private void ApplyShaper()
    {
        if (_pbo == null) return;
        var grid = new int[5, 3];
        for (int r = 0; r < 5; r++)
            for (int c = 0; c < 3; c++)
                grid[r, c] = (int)_shaperGrid[r, c].Value;
        bool ok = _pbo.SetCurveShaper(grid);
        Log(ok ? "✓ Curve Shaper 已应用" : "⚠ Curve Shaper 应用失败");
    }

    private void SaveProfile()
    {
        if (_co == null) return;
        if (!TryReadOffsetsFromGrid(out var offsets)) return;
        using var dlg = new SaveFileDialog { Filter = "CO 配置 (*.json)|*.json", FileName = "co-profile.json" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        var data = new CoProfileData
        {
            CpuName = CpuService.Instance.Cpu.info.cpuName,
            Offsets = offsets,
            PboScalar = (int)_numScalar.Value,
            FMax = (uint)_numFmax.Value,
            PptLimit = (int)_numPpt.Value,
            TdcLimit = (int)_numTdc.Value,
            EdcLimit = (int)_numEdc.Value,
            Bclk = _pbo.GetBclk() ?? 0,
        };
        CoProfile.Save(data, dlg.FileName);
        Log("✓ 配置已保存：" + dlg.FileName);
    }

    private void LoadProfile()
    {
        if (_co == null) return;
        using var dlg = new OpenFileDialog { Filter = "CO 配置 (*.json)|*.json" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        var data = CoProfile.Load(dlg.FileName);
        if (data == null) { MessageBox.Show("无法读取该配置。"); return; }
        SetGridFromOffsets(_coGrid, data.Offsets);
        if (data.PboScalar > 0) _numScalar.Value = Math.Clamp((decimal)data.PboScalar, _numScalar.Minimum, _numScalar.Maximum);
        if (data.FMax > 0) _numFmax.Value = Math.Clamp((decimal)data.FMax, _numFmax.Minimum, _numFmax.Maximum);
        if (data.PptLimit > 0) _numPpt.Value = Math.Clamp((decimal)data.PptLimit, _numPpt.Minimum, _numPpt.Maximum);
        if (data.TdcLimit > 0) _numTdc.Value = Math.Clamp((decimal)data.TdcLimit, _numTdc.Minimum, _numTdc.Maximum);
        if (data.EdcLimit > 0) _numEdc.Value = Math.Clamp((decimal)data.EdcLimit, _numEdc.Minimum, _numEdc.Maximum);
        Log("✓ 已加载配置：" + dlg.FileName + "（点击「应用 CO」生效）");
    }

    private void CheckForRecovery()
    {
        try
        {
            var entry = Journal.Read();
            if (entry == null || entry.Clean) return;

            // 逐核模式冻屏：精确识别冻屏核心 → 该核 +步长回退 → 断点续跑其余核心
            if (entry.Phase == "per-core" && entry.TestedCore >= 0 && entry.Offsets.Count > entry.TestedCore)
            {
                HandlePerCoreFreezeRecovery(entry);
                return;
            }

            // 全核/手动模式：无法定位单核，回滚到最后稳定配置
            var msg = "检测到上次会话未正常结束（可能因压测冻屏/强制重启）。\n\n" +
                      $"上次阶段：{entry.Phase}\n" +
                      $"崩溃前 CO：{string.Join(", ", entry.Offsets)}\n" +
                      $"最后稳定 CO：{string.Join(", ", entry.LastCleanOffsets)}\n\n" +
                      "是否回滚到最后稳定配置？";
            var res = MessageBox.Show(msg, "冻屏恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (res == DialogResult.Yes && entry.LastCleanOffsets.Count > 0)
            {
                if (_co.SetAll(entry.LastCleanOffsets))
                {
                    SetGridFromOffsets(_coGrid, entry.LastCleanOffsets);
                    Journal.MarkClean(entry.LastCleanOffsets, "冻屏恢复回滚");
                    Log("✓ 已回滚到最后稳定配置：" + string.Join(", ", entry.LastCleanOffsets));
                }
            }
        }
        catch { }
    }

    /// <summary>逐核调教冻屏恢复：识别冻屏核心，回退该核 +步长，并提示断点续跑。</summary>
    private void HandlePerCoreFreezeRecovery(JournalEntry entry)
    {
        int n = _co.PhysicalCoreCount;
        int frozenCore = entry.TestedCore;
        int frozenCo = entry.Offsets[frozenCore];
        int step = entry.StepOnError > 0 ? entry.StepOnError : 2;
        int maxBackoff = entry.MaxBackoff > 0 ? entry.MaxBackoff : 3;

        // 累计冻屏次数
        var freezeCounts = entry.FreezeCounts.Count == n
            ? new List<int>(entry.FreezeCounts)
            : Enumerable.Repeat(0, n).ToList();
        if (frozenCore >= 0 && frozenCore < n) freezeCounts[frozenCore]++;

        // 已测核心的稳定值
        var result = entry.CompletedOffsets.Count == n
            ? new List<int>(entry.CompletedOffsets)
            : Enumerable.Repeat(0, n).ToList();

        // 该核冻屏次数是否超限 → 自动跳过（体质较差）
        bool skip = frozenCore >= 0 && frozenCore < n && freezeCounts[frozenCore] >= maxBackoff;

        var resume = new ResumeState { Results = result, FreezeCounts = freezeCounts };
        int backoff = Math.Min(30, frozenCo + step);
        string desc;

        if (skip)
        {
            result[frozenCore] = 0;
            resume.StartCore = frozenCore + 1;
            resume.ResumeCore = -1;
            ApplyRecoveredCo(result);
            desc = $"核心 {frozenCore} 已冻屏 {freezeCounts[frozenCore]} 次（≥{maxBackoff}），体质较差，自动跳过（CO=0），从核心 {frozenCore + 1} 继续。";
            Log("⚠ " + desc);
        }
        else
        {
            result[frozenCore] = backoff;
            resume.StartCore = frozenCore;
            resume.ResumeCore = frozenCore;
            resume.ResumeCo = backoff;
            ApplyRecoveredCo(result);
            desc = $"冻屏核心 {frozenCore}（CO={frozenCo}）回退 +{step} → {backoff}，重测该核。";
            Log(desc);
        }

        // 全自动模式：不弹窗，直接续跑
        if (_chkAutoPilot.Checked)
        {
            Log("全自动模式：自动继续调教…");
            ContinuePerCoreAfterFreeze(resume, entry);
            return;
        }

        var msg = skip
            ? $"核心 {frozenCore} 已冻屏 {freezeCounts[frozenCore]} 次，体质较差，将被跳过（CO=0）。\n\n是否继续调教其余核心？"
            : $"核心 {frozenCore} 在 CO={frozenCo} 时冻屏，已回退 +{step} → {backoff}，将重测该核。\n\n是否继续调教？";
        var res = MessageBox.Show(msg, "冻屏恢复（逐核）", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (res == DialogResult.Yes)
            ContinuePerCoreAfterFreeze(resume, entry);
        else
            Log("已跳过冻屏恢复，CO 保持当前状态。");
    }

    private void ApplyRecoveredCo(List<int> recovered)
    {
        if (_co.SetAll(recovered))
            SetGridFromOffsets(_coGrid, recovered);
        else
            Log("⚠ 恢复 CO 写入校验未通过，请检查 SMU 接口。");
    }

    /// <summary>按恢复上下文继续逐核调教（支持重测冻屏核 / 跳过体质差核心）。</summary>
    private void ContinuePerCoreAfterFreeze(ResumeState resume, JournalEntry entry)
    {
        if (_tuner == null) return;
        var algos = entry.Algorithms is { Count: > 0 } ? entry.Algorithms : SelectedAlgorithms(_chkBkt, _chkVt3, _chkSvt);
        if (algos.Count == 0) algos = new List<string> { "BKT", "VT3" };

        var cfg = new TuningConfig
        {
            StartingCo = entry.StartingCo,
            StepOnError = entry.StepOnError > 0 ? entry.StepOnError : 2,
            SecondsPerRound = (int)_numSeconds.Value,
            Algorithms = algos,
            MaxBackoff = entry.MaxBackoff > 0 ? entry.MaxBackoff : 3,
        };

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _btnStop.Enabled = true;
        _stressRunning = true;
        _lblProgress.Text = resume.ResumeCore >= 0
            ? $"冻屏恢复：重测核心 {resume.ResumeCore}…"
            : $"冻屏恢复：从核心 {resume.StartCore} 继续逐核调教…";

        Task.Run(() =>
        {
            try { _tuner.RunPerCore(cfg, token, resume); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("调教异常：" + ex.Message); }
            finally { Ui(() => { _btnStop.Enabled = false; _cts = null; _stressRunning = false; }); }
        });
    }

    private void RefreshTelemetryAsync()
    {
        if (_telemetry == null || _telemetryBusy) return;
        // 压测期间可暂停实时监控，降低 SMU 争用
        if (_stressRunning && _chkPauseMonitor.Checked) return;
        _telemetryBusy = true;
        Task.Run(() =>
        {
            TelemetrySnapshot? s = null;
            try { s = _telemetry.Snapshot(); }
            catch { s = null; }
            finally { _telemetryBusy = false; }
            if (s == null) return;
            Ui(() => UpdateTelemetryUi(s));
        });
    }

    private void UpdateTelemetryUi(TelemetrySnapshot s)
    {
        try
        {
            _lastTele = s;
            _lblCpu.Text = $"{(s.CpuTemp.HasValue ? s.CpuTemp.Value.ToString("0.0") + "°C" : "-")}";
            _lblBclk.Text = $"BCLK: {(s.BclkCpu.HasValue ? s.BclkCpu.Value.ToString("0.00") : "-")} MHz";
            _lblEclk.Text = "eCLK: " + s.EclkMode;
            _lblPower.Text = $"PPT {s.PptCurrent?.ToString("0") ?? "-"}/{s.PptLimit}W  TDC {s.TdcCurrent?.ToString("0") ?? "-"}/{s.TdcLimit}A  EDC {s.EdcCurrent?.ToString("0") ?? "-"}/{s.EdcLimit}A";
            _lblVid.Text = $"VID: {(s.CpuVid.HasValue ? s.CpuVid.Value.ToString("0.000") + "V" : "-")}  THM {s.ThmValue?.ToString("0") ?? "-"}°C";

            // SOC 电压显示 + 阈值变色
            if (s.SocVoltage is > 0)
            {
                double socLimit = _isX3d ? _alertSettings.SocLimitX3d : _alertSettings.SocLimitNormal;
                bool over = s.SocVoltage > socLimit;
                _lblSoc.Text = $"SOC: {s.SocVoltage:0.000}V{(over ? " ⚠超限" : "")}";
                _lblSoc.ForeColor = over ? Color.Firebrick : SystemColors.ControlText;
            }
            else
            {
                _lblSoc.Text = "SOC: -";
            }

            EvaluateAlerts(s);

            for (int i = 0; i < _monGrid.Rows.Count; i++)
            {
                var r = _monGrid.Rows[i];
                if (i < s.CoreFreq.Length && s.CoreFreq[i] > 0) r.Cells[1].Value = s.CoreFreq[i].ToString("0");
                if (i < s.CoreEffFreq.Length && s.CoreEffFreq[i] > 0) r.Cells[2].Value = s.CoreEffFreq[i].ToString("0");
                if (i < s.CoreVid.Length && s.CoreVid[i] > 0) r.Cells[3].Value = s.CoreVid[i].ToString("0.000");
                if (i < s.CoOffsets.Length) r.Cells[4].Value = s.CoOffsets[i].ToString();
            }
        }
        catch { }
    }

    /// <summary>评估健康告警（SOC 超压、时钟拉伸、CO 过激进、温度、WHEA），去重后提示。</summary>
    private void EvaluateAlerts(TelemetrySnapshot s)
    {
        var alerts = HealthMonitor.Evaluate(s, s.CoOffsets, _isX3d, _alertSettings, _stressRunning);

        // WHEA 硬件错误检测：读事件日志较慢，移到后台线程避免卡 UI（每 10 个采样周期查一次，约 10 秒）
        _tickCounter++;
        if (_tickCounter % 10 == 0)
        {
            var since = _lastWheaCheck;
            _lastWheaCheck = DateTime.UtcNow;
            Task.Run(() =>
            {
                List<string> whea;
                try { whea = WheaMonitor.Check(since); }
                catch { return; }
                if (whea.Count == 0) return;
                Ui(() =>
                {
                    foreach (var w in whea)
                    {
                        if (_firedAlerts.Add(w))
                        {
                            Log("⚠ " + w);
                            _lblAlert.Text = "⚠ 检测到 WHEA 硬件错误！";
                        }
                    }
                });
            });
        }

        if (alerts.Count == 0)
        {
            if (_firedAlerts.Count > 0 || _lblAlert.Text.Length > 0)
            {
                _firedAlerts.Clear();
                _lblAlert.Text = "";
            }
            return;
        }

        var worst = alerts.OrderByDescending(a => a.Level).First();
        // 状态栏只显示简短级别提示，避免长文本换行撑破状态栏；完整消息走日志
        _lblAlert.Text = worst.Level switch
        {
            AlertLevel.Critical => "🔴 严重告警！",
            AlertLevel.Warning => "⚠ 存在告警",
            _ => "ℹ 有提示",
        };

        foreach (var a in alerts)
        {
            // 用固定 Key 去重，避免消息含动态数值导致每秒刷屏
            string key = string.IsNullOrEmpty(a.Key) ? a.Message : a.Key;
            if (!_firedAlerts.Add(key)) continue;
            Log((a.Level == AlertLevel.Critical ? "🔴 " : a.Level == AlertLevel.Warning ? "⚠ " : "ℹ ") + a.Message);
            if (a.Level == AlertLevel.Critical)
                MessageBox.Show(a.Message, "AmdCoTuner 严重告警", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
