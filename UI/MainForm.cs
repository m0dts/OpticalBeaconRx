using System.Globalization;
using OpticalBeaconRx.Core;
using NAudio.Wave;

namespace OpticalBeaconRx.UI;

public sealed class MainForm : Form
{
    readonly AppSettings _cfg = AppSettings.Load();
    readonly NmeaReader _nmea = new();
    Receiver _rx;
    WasapiRawCapture _wave;
    VtStreamInput _vt;
    TextBox txtStream;
    const string StreamItem = "vlfrx-tools TCP stream";
    bool Running => _wave != null || _vt != null;
    ComboBox cbSource;
    bool StreamSelected => cbSource?.SelectedIndex == 1;
    List<WasapiRawCapture.DeviceInfo> _devices = new();
    bool _decoding;
    DateTime? _nextAutoStart;

    // controls
    ComboBox cbDevice, cbRate, cbPort, cbBaud, cbFft, cbCode;
    Label lblRate, lblDev;
    Button btnSoundCpl;
    DeviceWatcher _devWatch;
    static readonly string[] AllRates = { "44100", "48000", "96000", "192000" };
    CheckBox chkInvert, chkSwap, chkAutoScale, chkAuto, chkRecWav, chkRecBb;
    NumericUpDown nuTSearch, nuTStep, nuList, nuNorm;
    TextBox txtKnown;
    NumericUpDown nuSmooth, nuOffset, nuCentre, nuSpan, nuDbMin, nuDbMax, nuCarrier, nuSym, nuChars, nuCrc, nuRepeat, nuSearch, nuStep, nuRetain, nuSlot;
    ProgressBar pbSlot; Label lblSlot, lblGps;
    DateTimePicker dtStart;          // date only
    NumericUpDown nuStartH, nuStartM;
    Button btnStart, btnDecode, btnDecodeFile, btnSaveBb, btnRecDir;
    TextBox txtRecDir, txtLog;
    StatusBarControl lblStatus;
    Label lblDuration, lblProgress, lblPpsDetail;
    WaterfallControl wf;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };

    public MainForm()
    {
        Text = $"OpticalBeaconRx {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}";
        Width = 1400; Height = 900;
        Font = new Font("Segoe UI", 9);
        BuildUi();
        LoadSettingsToUi();
        RefreshDevices();
        // soundcard plugged in / removed / format changed in Windows: refresh the list (not while capturing)
        try
        {
            _devWatch = new DeviceWatcher(this);
            _devWatch.Changed += () => { if (!Running) { LogMsg("Soundcards changed: list refreshed"); RefreshDevices(); } };
        }
        catch (Exception ex) { LogMsg("Soundcard change notifications unavailable: " + ex.Message); }
        _timer.Tick += (_, _) => OnTimer();
        _timer.Start();
        _nmea.Error += m => Ui(() => LogMsg("Serial: " + m));
    }

    // ---------------- UI construction ----------------

    void BuildUi()
    {
        var left = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, Width = 392, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(4)
        };

        // --- Input ---
        var gIn = Group("Input", out var tIn);
        cbDevice = Combo(); cbRate = Combo(); cbPort = Combo(); cbBaud = Combo();
        cbRate.Items.AddRange(AllRates);
        cbBaud.Items.AddRange(new object[] { "4800", "9600", "19200", "38400", "57600", "115200" });
        chkInvert = new CheckBox();   // forced-negative PPS removed: polarity is always learned automatically
        chkSwap = new CheckBox { Text = "Swap L/R (PPS on left)", AutoSize = true };
        nuOffset = Num(-5, 5, 0, 1); nuOffset.Width = 60;
        nuSmooth = Num(0, 60, 0, 1); nuSmooth.Value = 15; nuSmooth.Width = 60;
        var btnRefresh = new Button { Text = "Refresh", AutoSize = true };
        btnRefresh.Click += (_, _) => RefreshDevices();
        btnStart = new Button { Text = "Start", Width = 100, Height = 28, BackColor = Color.FromArgb(200, 240, 200) };
        btnStart.Click += (_, _) => { if (!Running) StartCapture(); else StopCapture(); };
        txtStream = new TextBox { Width = 170, Text = _cfg.StreamAddress };
        _tips.SetToolTip(txtStream, "host:port of a vlfrx-tools server that is already UTC-timestamped (vttime). " +
            "Both vtvorbis (Ogg/Vorbis) and raw vtcat streams are recognised automatically.");
        cbSource = Combo();
        cbSource.Items.AddRange(new object[] { "Soundcard", StreamItem });
        cbSource.SelectedIndex = _cfg.InputSource == "Stream" || _cfg.AudioDevice == StreamItem ? 1 : 0;
        cbSource.SelectedIndexChanged += (_, _) => UpdateInputMode();
        var startRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        startRow.Controls.Add(btnStart); startRow.Controls.Add(btnRefresh);
        btnListen = new Button { Width = 36, Height = 28, Font = new Font("Segoe MDL2 Assets", 11), AccessibleName = "Listen",
                                 Padding = Padding.Empty, UseCompatibleTextRendering = true };
        btnListen.Click += (_, _) => { _listen = !_listen; ApplyListen(); };
        _tips.SetToolTip(btnListen, "Listen to the received signal on Windows' default output (the PPS channel is not played).");
        startRow.Controls.Add(btnListen);
        tbListen = new TrackBar { AutoSize = false, Width = 200, Height = 26, Minimum = -20, Maximum = 60, SmallChange = 1, LargeChange = 5,
                                  TickStyle = TickStyle.None, Margin = new Padding(0, 2, 0, 0), AccessibleName = "Listen level",
                                  Value = Math.Clamp(_cfg.ListenDb, -20, 60) };
        lblListenDb = new Label { AutoSize = true, Margin = new Padding(0, 5, 0, 0) };
        tbListen.ValueChanged += (_, _) =>
        {
            _cfg.ListenDb = tbListen.Value;
            if (_monitor is { } m) m.GainDb = tbListen.Value;
            ShowListen();
        };
        _tips.SetToolTip(tbListen, "Listening level relative to the input. Affects only what you hear, not the reception or recordings.");
        var listenRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        listenRow.Controls.Add(tbListen); listenRow.Controls.Add(lblListenDb);
        ShowListen();
        Row(tIn, "Source", cbSource);
        Row(tIn, "Soundcard", cbDevice);
        lblDev = new Label { AutoSize = true, MaximumSize = new Size(200, 0), ForeColor = Color.Firebrick, Margin = new Padding(3, 0, 0, 4), Visible = false };
        Row(tIn, "", lblDev);
        Row(tIn, "Host:port", txtStream);
        Row(tIn, "Sample rate", cbRate);
        lblRate = new Label { AutoSize = true, MaximumSize = new Size(200, 0), ForeColor = Color.DimGray, Margin = new Padding(3, 0, 0, 4) };
        Row(tIn, "", lblRate);
        btnSoundCpl = new Button { Text = "Sound settings...", AutoSize = true, Margin = new Padding(3, 0, 3, 6) };
        btnSoundCpl.Click += (_, _) =>
        {
            // classic Sound dialog, Recording tab: device > Properties > Advanced sets the rate and channels
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "mmsys.cpl,,1") { UseShellExecute = true }); }
            catch (Exception ex) { LogMsg("Could not open Sound settings: " + ex.Message); }
        };
        _tips.SetToolTip(btnSoundCpl, "Opens Windows' Recording devices. Select the soundcard > Properties > Advanced > Default Format " +
            "to set its sample rate and channels. The list here updates by itself when you click Apply.");
        Row(tIn, "", btnSoundCpl);
        cbDevice.SelectedIndexChanged += (_, _) => DeviceChosen();
        Row(tIn, "NMEA port", cbPort);
        Row(tIn, "Baud", cbBaud);
        Row(tIn, "", startRow);
        Row(tIn, "Listen level", listenRow);
        // Input group: short labels, so a narrow label column and wide boxes (soundcard names are long)
        tIn.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, 78);
        const int inW = 265;
        cbSource.Width = cbDevice.Width = cbRate.Width = cbPort.Width = cbBaud.Width = txtStream.Width = inW;
        lblDev.MaximumSize = lblRate.MaximumSize = new Size(inW, 0);
        nuSmooth.ValueChanged += (_, _) => { if (_rx != null) _rx.SmoothSeconds = (int)nuSmooth.Value; };
        nuOffset.ValueChanged += (_, _) => { if (_rx != null) _rx.LabelOffset = (int)nuOffset.Value; };
        chkSwap.CheckedChanged += (_, _) => { if (_rx != null) _rx.SwapChannels = chkSwap.Checked; };
        left.Controls.Add(gIn);

        // --- Display ---
        var gDisp = Group("Spectrum / waterfall", out var tD);
        nuCarrier = Num(1, 200000, 6, 0.001m);
        nuCentre = Num(0, 200000, 3, 1); nuCentre.Width = 120;
        nuSpan = Num(1, 200000, 0, 1);                       // whole Hz
        var btnCentreLo = new Button { Text = "LO", Width = 44, Height = 23 };
        btnCentreLo.Click += (_, _) => nuCentre.Value = Clamp(nuCentre, (double)nuCarrier.Value);
        var cp = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        cp.Controls.Add(nuCentre); cp.Controls.Add(btnCentreLo);
        cbFft = Combo(); cbFft.Width = 90;
        foreach (var n in new[] { 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288 }) cbFft.Items.Add(n.ToString());
        lblBin = new Label { AutoSize = true, Margin = new Padding(4, 6, 0, 0) };
        var fftPanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        fftPanel.Controls.Add(cbFft); fftPanel.Controls.Add(lblBin);
        cbOverlap = Combo(); cbOverlap.Width = 90;
        cbOverlap.Items.AddRange(new object[] { "0%", "25%", "50%", "75%", "87.5%", "93.75%" });
        lblOverlap = new Label { AutoSize = true, Margin = new Padding(4, 6, 0, 0) };
        var ovp = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        ovp.Controls.Add(cbOverlap); ovp.Controls.Add(lblOverlap);
        // dB scale is always automatic
        chkAutoScale = new CheckBox { Checked = true };
        nuDbMin = Num(-250, 50, 0, 5); nuDbMax = Num(-250, 50, 0, 5);
        chkWide = new CheckBox { Text = "Show full band", AutoSize = true, Checked = _cfg.ShowWide };
        chkWide.CheckedChanged += (_, _) => { wide.Visible = chkWide.Checked; _cfg.ShowWide = chkWide.Checked; };
        cbDecim = Combo(); cbDecim.Width = 90;
        cbDecim.Items.AddRange(new object[] { "1", "4", "16", "48", "160", "480" });
        var chkRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        chkRow.Controls.Add(chkWide);
        var btnLongFft = new Button { Text = "FFT from Recording...", AutoSize = true };
        btnLongFft.Click += (_, _) =>
            new LongFftForm(txtRecDir.Text, _rx?.CarrierHz ?? (double)nuCarrier.Value, _rx?.Store).Show(this);
        lblDecim = new Label { AutoSize = true, Margin = new Padding(4, 6, 0, 0) };
        var zp = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        zp.Controls.Add(cbDecim); zp.Controls.Add(lblDecim);
        Row(tD, "Carrier / LO (Hz)", nuCarrier);
        Row(tD, "FFT size", fftPanel);
        Row(tD, "FFT overlap", ovp);
        Row(tD, "Decimation", zp);
        Row(tD, "", chkRow);
        Row(tD, "", btnLongFft);
        cbDecim.SelectedIndexChanged += (_, _) => OnDecimationChanged();
        cbFft.SelectedIndexChanged += (_, _) => OnDecimationChanged();
        cbRate.SelectedIndexChanged += (_, _) => UpdateBinLabel();
        EventHandler disp = (_, _) => ApplyDisplay();
        nuCentre.ValueChanged += disp; nuSpan.ValueChanged += disp; cbFft.SelectedIndexChanged += disp;
        cbOverlap.SelectedIndexChanged += disp;
        cbOverlap.SelectedIndexChanged += (_, _) => UpdateBinLabel();
        left.Controls.Add(gDisp);

        // --- Decoder ---
        var gDec = Group("Decoder", out var tE);
        nuSym = Num(1, 3600, 0, 1);                          // whole seconds
        nuChars = Num(1, 300, 0, 1);
        cbCode = Combo();
        foreach (var p in EbNautCodec.PolyList) cbCode.Items.Add(p.Alias);
        nuCrc = Num(0, 32, 0, 1);
        dtStart = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", Width = 98 };
        nuStartH = Num(0, 23, 0, 1); nuStartH.Width = 40;
        nuStartM = Num(0, 59, 0, 1); nuStartM.Width = 40;
        var timeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        timeRow.Controls.Add(dtStart);
        timeRow.Controls.Add(nuStartH);
        timeRow.Controls.Add(new Label { Text = ":", AutoSize = true, Margin = new Padding(0, 6, 0, 0) });
        timeRow.Controls.Add(nuStartM);
        var btnNow = new Button { Text = "Next", Width = 44, Height = 23, Margin = new Padding(3, 0, 0, 0) };
        btnNow.Click += (_, _) => SetStart(NextWholeMinuteUtc());
        timeRow.Controls.Add(btnNow);
        nuRepeat = Num(0, 100000, 1, 1);
        nuSearch = Num(0, 10, 4, 0.001m);
        nuStep = Num(0.0001m, 1, 4, 0.0005m);
        nuTSearch = Num(0, 120, 2, 0.1m);
        nuTStep = Num(0.01m, 10, 2, 0.01m); nuTStep.Value = 0.1m;
        txtKnown = new TextBox { Width = 170, CharacterCasing = CharacterCasing.Upper, PlaceholderText = "optional, for analysis" };
        chkAuto = new CheckBox { Text = "Auto decode at message end", AutoSize = true };
        lblDuration = new Label { AutoSize = true };
        lblProgress = new Label { AutoSize = true };
        var durPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
        durPanel.Controls.Add(lblDuration); durPanel.Controls.Add(lblProgress);
        btnDecode = new Button { Text = "Decode", AutoSize = true };
        btnDecodeFile = new Button { Text = ".ebb file...", AutoSize = true };
        btnStopDecode = new Button { Text = "Stop", AutoSize = true, Enabled = false };
        btnDecode.Click += async (_, _) => await DecodeAsync(StartUtc(), null);
        btnDecodeFile.Click += async (_, _) => await DecodeFileAsync();
        btnStopDecode.Click += (_, _) => { _decCts?.Cancel(); btnStopDecode.Text = "Stopping..."; };
        var decBtns = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        decBtns.Controls.Add(btnDecode); decBtns.Controls.Add(btnDecodeFile);
        decBtns.Controls.Add(btnStopDecode);

        // enable boxes, then one settings block per enabled decoder (blank when both are off)
        chkDecEb = new CheckBox { Text = "EbNaut", AutoSize = true, Checked = _cfg.EbNautEnabled };
        chkDecQ65 = new CheckBox { Text = "Q65", AutoSize = true, Checked = _cfg.Q65Enabled, Margin = new Padding(16, 3, 3, 3) };
        var enRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
        enRow.Controls.Add(chkDecEb); enRow.Controls.Add(chkDecQ65);
        SpanRow(tE, enRow);

        pnlEb = SubTable();
        Row(pnlEb, "Symbol period (s)", nuSym);
        Row(pnlEb, "Characters", nuChars);
        Row(pnlEb, "Code", cbCode);
        Row(pnlEb, "CRC bits", nuCrc);
        Row(pnlEb, "Start (UTC)", timeRow);
        nuRepeat.Width = 60; chkAuto.Text = "Auto decode"; chkAuto.Margin = new Padding(8, 4, 0, 0);
        var repRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        repRow.Controls.Add(nuRepeat); repRow.Controls.Add(chkAuto);
        Row(pnlEb, "Repeat (min)", repRow);
        Row(pnlEb, "", durPanel);
        Row(pnlEb, "", decBtns);
        var lnkAdv = new LinkLabel { Text = "Advanced ▸", AutoSize = true, Margin = new Padding(0, 4, 0, 2) };
        pnlEbAdv = SubTable(); pnlEbAdv.Visible = _cfg.EbAdvancedOpen;
        if (_cfg.EbAdvancedOpen) lnkAdv.Text = "Advanced ▾";
        lnkAdv.LinkClicked += (_, _) => { pnlEbAdv.Visible = !pnlEbAdv.Visible; lnkAdv.Text = pnlEbAdv.Visible ? "Advanced ▾" : "Advanced ▸"; };
        SpanRow(pnlEb, lnkAdv);
        SpanRow(pnlEb, pnlEbAdv);
        SpanRow(tE, pnlEb);

        // Q65 main settings (jt9 path, depth and status stay on the Q65 tab)
        cbQ65Sub = Combo(); cbQ65Sub.Width = 50; cbQ65Sub.Items.AddRange(new object[] { "A", "B", "C", "D", "E" });
        cbQ65Sub.SelectedItem = _cfg.Q65SubMode; if (cbQ65Sub.SelectedIndex < 0) cbQ65Sub.SelectedItem = "A";
        cbQ65Tr = Combo(); cbQ65Tr.Width = 60; cbQ65Tr.Items.AddRange(new object[] { "15", "30", "60", "120", "300" });
        cbQ65Tr.SelectedItem = _cfg.Q65Period.ToString(); if (cbQ65Tr.SelectedIndex < 0) cbQ65Tr.SelectedItem = "300";
        nuQ65Freq = Num(100, 5000, 1, 1); nuQ65Freq.Value = Clamp(nuQ65Freq, _cfg.Q65FreqHz);
        nuQ65Tol = Num(5, 500, 0, 5); nuQ65Tol.Value = Clamp(nuQ65Tol, _cfg.Q65TolHz);
        var q65Mode = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        q65Mode.Controls.Add(cbQ65Tr); q65Mode.Controls.Add(new Label { Text = "s  sub", AutoSize = true, Margin = new Padding(2, 6, 2, 0) }); q65Mode.Controls.Add(cbQ65Sub);
        pnlQ65 = SubTable();
        Row(pnlQ65, "Q65 period", q65Mode);
        nuQ65Freq.Width = 80; nuQ65Tol.Width = 60;
        var q65F = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        q65F.Controls.Add(nuQ65Freq); q65F.Controls.Add(new Label { Text = "±", AutoSize = true, Margin = new Padding(2, 6, 2, 0) }); q65F.Controls.Add(nuQ65Tol);
        Row(pnlQ65, "Q65 freq (Hz)", q65F);
        SpanRow(tE, pnlQ65);

        EventHandler decEn = (_, _) =>
        {
            pnlEb.Visible = chkDecEb.Checked;
            pnlQ65.Visible = chkDecQ65.Checked;
            if (!chkDecEb.Checked) chkAuto.Checked = false;
            ApplyQ65();
        };
        // only one decoder at a time: ticking one unticks the other (both may be off)
        chkDecEb.CheckedChanged += (_, _) => { if (chkDecEb.Checked && chkDecQ65.Checked) chkDecQ65.Checked = false; };
        chkDecQ65.CheckedChanged += (_, _) => { if (chkDecQ65.Checked && chkDecEb.Checked) chkDecEb.Checked = false; };
        chkDecEb.CheckedChanged += decEn; chkDecQ65.CheckedChanged += decEn;
        if (chkDecEb.Checked && chkDecQ65.Checked) chkDecQ65.Checked = false;   // older settings may have both on
        pnlEb.Visible = chkDecEb.Checked; pnlQ65.Visible = chkDecQ65.Checked;
        EventHandler decChanged = (_, _) => UpdateDuration();
        nuSym.ValueChanged += decChanged; nuChars.ValueChanged += decChanged; cbCode.SelectedIndexChanged += decChanged;
        nuCrc.ValueChanged += decChanged; dtStart.ValueChanged += decChanged;
        nuStartH.ValueChanged += decChanged; nuStartM.ValueChanged += decChanged;
        nuCarrier.ValueChanged += (_, _) => { wf.MarkerHz = (double)nuCarrier.Value; if (DecimD > 1) ApplyDisplay(); wf.Invalidate(); if (wide != null) { wide.MarkerHz = wf.MarkerHz; wide.Invalidate(); } };
        nuCarrier.Leave += (_, _) => ApplyCarrier();
        chkAuto.CheckedChanged += (_, _) => { _nextAutoStart = chkAuto.Checked ? StartUtc() : null; };
        left.Controls.Add(gDec);
        // --- Recording ---
        txtRecDir = new TextBox { Width = 170 };
        btnRecDir = new Button { Text = "...", Width = 30 };
        btnRecDir.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = txtRecDir.Text };
            if (d.ShowDialog(this) == DialogResult.OK) { txtRecDir.Text = d.SelectedPath; ApplyRecording(); }
        };
        var dirPanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        dirPanel.Controls.Add(txtRecDir); dirPanel.Controls.Add(btnRecDir);
        chkRecWav = new CheckBox { Text = "UTC-locked resampled WAV (hourly)", AutoSize = true };
        chkRecBb = new CheckBox { Text = "Baseband .ebb at carrier (UTC slots)", AutoSize = true };
        nuRetain = Num(1, 168, 0, 1);
        nuSlot = Num(1, 1440, 0, 1);
        pbSlot = new ProgressBar { Width = 170, Height = 16, Maximum = 1000 };
        lblSlot = new Label { AutoSize = true, MaximumSize = new Size(190, 0) };
        btnSaveBb = new Button { Text = "Save buffered baseband...", AutoSize = true };
        btnSaveBb.Click += (_, _) => SaveBuffered();
        lblSlot.MaximumSize = new Size(420, 0);
        pbSlot.Width = 250;
        // horizontal layout for the tab below the waterfall
        var tRec = new TableLayoutPanel { ColumnCount = 6, RowCount = 3, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(6) };
        for (int i = 0; i < 6; i++) tRec.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Label L(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(12, 6, 4, 0) };
        tRec.Controls.Add(L("Folder"), 0, 0); tRec.Controls.Add(dirPanel, 1, 0);
        tRec.Controls.Add(L("Slot length (min)"), 2, 0); tRec.Controls.Add(nuSlot, 3, 0);
        tRec.Controls.Add(L("Keep in RAM (h)"), 4, 0); tRec.Controls.Add(nuRetain, 5, 0);
        tRec.Controls.Add(chkRecWav, 1, 1);
        tRec.Controls.Add(L("Current slot"), 2, 1); tRec.Controls.Add(pbSlot, 3, 1);
        tRec.Controls.Add(btnSaveBb, 5, 1);
        tRec.Controls.Add(chkRecBb, 1, 2);
        tRec.Controls.Add(lblSlot, 3, 2); tRec.SetColumnSpan(lblSlot, 3);
        nuSlot.Width = nuRetain.Width = 80;
        chkRecWav.CheckedChanged += (_, _) => ApplyRecording();
        chkRecBb.CheckedChanged += (_, _) => ApplyRecording();
        txtRecDir.Leave += (_, _) => ApplyRecording();
        nuRetain.ValueChanged += (_, _) => ApplyRecording();
        nuSlot.ValueChanged += (_, _) => ApplyRecording();

        // --- right side ---
        lblStatus = new StatusBarControl { Dock = DockStyle.Top, Height = 54 };
        wf = new WaterfallControl { Dock = DockStyle.Fill, ZoomButtons = true, ShowCarrierSnr = true };
        wf.ZoomChanged += () =>
        {
            if (wide != null) { wide.HighlightMin = wf.FMin; wide.HighlightMax = wf.FMax; wide.Invalidate(); }
        };
        txtLog = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Font = new Font("Consolas", 9), BackColor = Color.White };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(wf);
        wide = new WaterfallControl { Dock = DockStyle.Top, Height = 140, ShowWaterfall = false, FMin = 0, FMax = 24000, AutoScale = true };
        wide.Visible = _cfg.ShowWide;
        split.Panel1.Controls.Add(wide);   // added after the Fill control so it docks on top
        var tabs = new TabControl { Dock = DockStyle.Fill };
        _tabs = tabs;
        _pgDecodes = new TabPage("Decodes");
        lvDecodes = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true, Font = new Font("Consolas", 10) };
        foreach (var (h, w) in new[] { ("Decoded (UTC)", 150), ("Message start", 150), ("Message", 200), ("Eb/N0 | S/N dB", 110), ("df Hz", 90), ("Carrier Hz", 120), ("dt s", 60), ("Code", 140) })
            lvDecodes.Columns.Add(h, w);
        var ctx = new ContextMenuStrip();
        ctx.Items.Add("Copy", null, (_, _) =>
        {
            var rows = lvDecodes.SelectedItems.Cast<ListViewItem>().Select(i => string.Join("\t", i.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)));
            var txt = string.Join(Environment.NewLine, rows);
            if (txt.Length > 0) Clipboard.SetText(txt);
        });
        ctx.Items.Add("Clear list", null, (_, _) => lvDecodes.Items.Clear());
        lvDecodes.ContextMenuStrip = ctx;
        _pgDecodes.Controls.Add(lvDecodes);
        tabs.TabPages.Add(_pgDecodes);
        _pgQuality = new TabPage("Decode quality");
        qualityPlot = new QualityPlot { Dock = DockStyle.Fill };
        _pgQuality.Controls.Add(qualityPlot);
        tabs.TabPages.Add(_pgQuality);
        lvDecodes.DoubleClick += (_, _) =>
        {
            if (lvDecodes.SelectedItems.Count == 0 || lvDecodes.SelectedItems[0].Tag is not QualityInfo q) return;
            qualityPlot.SetData(q.Title, q.Start, q.Duration, q.Blocks);
            _tabs.SelectedTab = _pgQuality;
        };
        BuildEbNautAdvanced();
        BuildQ65Settings();
        var pgRec = new TabPage("Recording") { AutoScroll = true };
        pgRec.Controls.Add(tRec);
        var pgLog = new TabPage("Debug");
        pgLog.Controls.Add(txtLog);
        tabs.TabPages.Add(pgRec);
        tabs.TabPages.Add(BuildGpsTab());
        tabs.TabPages.Add(BuildScopeTab());
        tabs.TabPages.Add(pgLog);
        split.Panel2.Controls.Add(tabs);

        Controls.Add(split);
        Controls.Add(lblStatus);
        Controls.Add(left);
        Load += (_, _) => { split.SplitterDistance = Math.Max(100, split.Height - 180); };
    }

    // ---------------- PPS scope tab ----------------

    Panel scopePanel;
    NumericUpDown nuPpsMin;

    TabPage BuildScopeTab()
    {
        var pg = new TabPage("PPS scope");
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, WrapContents = false };
        nuPpsMin = Num(0.0001m, 0.5m, 4, 0.001m); nuPpsMin.Value = 0.003m; nuPpsMin.Width = 80;
        nuPpsMin.ValueChanged += (_, _) => { if (_rx != null) _rx.PpsMinLevel = (double)nuPpsMin.Value; };
        top.Controls.Add(new Label { Text = "Min PPS spike level (FS=1):", AutoSize = true, Margin = new Padding(4, 7, 4, 0) });
        top.Controls.Add(nuPpsMin);
        top.Controls.Add(new Label { Text = "Smoothing (s):", AutoSize = true, Margin = new Padding(12, 7, 4, 0) });
        top.Controls.Add(nuSmooth);
        top.Controls.Add(new Label { Text = "UTC adjust (s):", AutoSize = true, Margin = new Padding(12, 7, 4, 0) });
        top.Controls.Add(nuOffset);
        chkSwap.Margin = new Padding(12, 5, 4, 0);
        top.Controls.Add(chkSwap);
        top.Controls.Add(new Label { Text = "Timing:", AutoSize = true, Margin = new Padding(12, 7, 4, 0) });
        cbPpsMode = Combo(); cbPpsMode.Width = 150;
        cbPpsMode.Items.AddRange(new object[] { "Edge (raw pulse)", "Centroid (RC-shaped)" });
        cbPpsMode.SelectedIndex = _cfg.PpsCentroid ? 1 : 0;
        cbPpsMode.SelectedIndexChanged += (_, _) => { if (_rx != null) _rx.PpsCentroid = cbPpsMode.SelectedIndex == 1; };
        _tips.SetToolTip(cbPpsMode, "Edge: times a raw PPS pulse by its leading edge. Centroid (as vlfrx-tools vttime): times the centre of " +
            "a pulse shaped by an RC low-pass into a smooth ~2 ms hump - sub-microsecond, no cycle ambiguity.");
        top.Controls.Add(cbPpsMode);
        top.Controls.Add(new Label { Text = "Trace = 1.25 s of the PPS channel, triggered on the PPS edge; dashed = detect threshold.", AutoSize = true, Margin = new Padding(12, 7, 4, 0) });
        lblPpsDetail = new Label { Dock = DockStyle.Top, Height = 36, Font = new Font("Consolas", 9), Padding = new Padding(6, 2, 4, 2) };
        scopePanel = new DoubleBufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Black };
        scopePanel.Paint += PaintScope;
        pg.Controls.Add(scopePanel);
        pg.Controls.Add(lblPpsDetail);
        pg.Controls.Add(top);
        return pg;
    }

    sealed class DoubleBufferedPanel : Panel { public DoubleBufferedPanel() { DoubleBuffered = true; ResizeRedraw = true; } }

    void PaintScope(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        var r = scopePanel.ClientRectangle;
        using var font = new Font("Segoe UI", 8);
        if (_rx == null) { g.DrawString("Start capture to see the PPS channel", font, Brushes.Gray, 8, 8); return; }
        // pulse close-up on the right
        int pw = Math.Min(300, Math.Max(0, r.Width / 3));
        if (pw > 80) PaintPulse(g, new Rectangle(r.Right - pw, r.Top, pw, r.Height), font);
        r.Width -= pw + 4;
        int w = Math.Max(10, r.Width - 50);
        var (mn, mx, trig) = _rx.GetScope(w);
        if (mn == null) return;
        g.DrawString(trig ? "TRIGGERED on PPS edge" : "free running (no PPS edge)", font, trig ? Brushes.Lime : Brushes.Orange, r.Width - 150, 2);
        if (trig)
        {
            int tx = 50 + (int)(w * _rx.ScopePreFraction);
            using var tp = new Pen(Color.FromArgb(110, 0, 200, 255));
            g.DrawLine(tp, tx, 0, tx, r.Height);
        }
        float peak = 1e-4f;
        for (int i = 0; i < w; i++) peak = Math.Max(peak, Math.Max(Math.Abs(mn[i]), Math.Abs(mx[i])));
        float scale = 1.1f * peak;
        float mid = r.Height / 2f, half = r.Height / 2f - 6;
        float Y(float v) => mid - v / scale * half;
        g.DrawLine(Pens.DimGray, 50, mid, r.Width, mid);
        g.DrawString($"+{scale:0.0000}", font, Brushes.Gray, 2, 2);
        g.DrawString($"-{scale:0.0000}", font, Brushes.Gray, 2, r.Height - 14);
        g.DrawString($"R={(chkSwap.Checked ? "left" : "right")} ch", font, Brushes.Gray, 2, mid - 7);
        // threshold (half of spike peak) in the detected polarity
        float thr = (float)(_rx.PpsLevel * 0.5) * (_rx.PpsNegative ? -1 : 1);
        using (var tp = new Pen(Color.FromArgb(180, 255, 200, 0)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
            g.DrawLine(tp, 50, Y(thr), r.Width, Y(thr));
        using var minPen = new Pen(Color.FromArgb(120, 255, 80, 80)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
        float ml = (float)_rx.PpsMinLevel;
        if (ml < scale) { g.DrawLine(minPen, 50, Y(ml), r.Width, Y(ml)); g.DrawLine(minPen, 50, Y(-ml), r.Width, Y(-ml)); }
        for (int i = 0; i < w; i++) g.DrawLine(Pens.Lime, 50 + i, Y(mx[i]), 50 + i, Math.Max(Y(mx[i]) + 1, Y(mn[i])));
        // 0.25 s ticks
        for (int k = 0; k <= 5; k++)
        {
            int x = 50 + (int)(w * k * 0.25 / 1.25);
            g.DrawLine(Pens.DimGray, x, r.Height - 4, x, r.Height);
        }
    }

    void PaintPulse(Graphics g, Rectangle r, Font font)
    {
        using (var bg = new SolidBrush(Color.FromArgb(14, 14, 22))) g.FillRectangle(bg, r);
        g.DrawRectangle(Pens.DimGray, r.X, r.Y, r.Width - 1, r.Height - 1);
        var pulses = _rx.GetPulses();
        g.DrawString("Pulse shape (last 8)", font, Brushes.Gray, r.X + 4, r.Y + 2);
        if (pulses.Count == 0) { g.DrawString("waiting for a PPS edge", font, Brushes.DimGray, r.X + 4, r.Y + 18); return; }
        double rate = _rx.NominalRate, pre = Receiver.PulsePreSec, span = pre + Receiver.PulsePostSec;
        float peak = 1e-4f;
        foreach (var p in pulses) foreach (var v in p.s) peak = Math.Max(peak, Math.Abs(v));
        float scale = 1.1f * peak;
        float top = r.Y + 18, bot = r.Bottom - 16, mid = (top + bot) / 2, half = (bot - top) / 2;
        float X(double tSec) => r.X + (float)((tSec + pre) / span * r.Width);   // t = 0 at the timed edge
        float Y(float v) => mid - v / scale * half;
        g.DrawLine(Pens.DimGray, r.X, mid, r.Right, mid);
        for (int ms = -2; ms <= 10; ms += 2)
        {
            float x = X(ms / 1000.0);
            using var gp = new Pen(ms == 0 ? Color.FromArgb(140, 0, 200, 255) : Color.FromArgb(40, 255, 255, 255));
            g.DrawLine(gp, x, top, x, bot);
            g.DrawString($"{ms}", font, Brushes.Gray, x - 6, bot + 1);
        }
        g.DrawString("ms", font, Brushes.Gray, r.Right - 20, bot + 1);
        for (int k = 0; k < pulses.Count; k++)
        {
            var (s, frac) = pulses[k];
            bool last = k == pulses.Count - 1;
            int alpha = last ? 255 : 50 + 150 * k / Math.Max(1, pulses.Count - 1) / 2;
            using var pen = new Pen(last ? Color.Lime : Color.FromArgb(alpha, 120, 200, 120));
            int preN = (int)Math.Ceiling(pre * rate);
            var pts = new PointF[s.Length];
            // sample i is at (i - preN - frac) samples from the edge, so all pulses line up on their timed edge
            for (int i = 0; i < s.Length; i++) pts[i] = new PointF(X((i - preN - frac) / rate), Y(s[i]));
            g.DrawLines(pen, pts);
        }
    }

    // ---------------- Decoder search tab ----------------

    // ---------------- Q65 ----------------

    readonly Q65Runner _q65 = new();
    CheckBox chkDecEb, chkDecQ65, chkQ65Keep;
    TableLayoutPanel pnlEb, pnlQ65, pnlEbAdv;
    TextBox txtJt9;
    ComboBox cbQ65Sub, cbQ65Tr;
    NumericUpDown nuQ65Freq, nuQ65Tol, nuQ65Depth;
    Label lblQ65Status;
    readonly ToolTip _tips = new() { AutoPopDelay = 20000 };
    /// <summary>EbNaut advanced search settings, in the collapsible "Advanced" block of the EbNaut decoder area.</summary>
    void BuildEbNautAdvanced()
    {
        FlowLayoutPanel Pair(Control a, string mid, Control b)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            f.Controls.Add(a); f.Controls.Add(new Label { Text = mid, AutoSize = true, Margin = new Padding(2, 6, 2, 0) }); f.Controls.Add(b);
            return f;
        }
        foreach (var n in new[] { nuSearch, nuStep, nuTSearch, nuTStep }) n.Width = 72;
        nuList = Num(0, 100000, 0, 500); nuList.Value = Clamp(nuList, _cfg.ListSize); nuList.Width = 72;
        nuNorm = Num(0, 1000, 0, 1); nuNorm.Value = Clamp(nuNorm, _cfg.NormSymbols); nuNorm.Width = 60;
        txtKnown.Width = 170;
        var fs = Pair(nuSearch, "step", nuStep);
        var ts = Pair(nuTSearch, "step", nuTStep);
        var ln = Pair(nuList, "norm", nuNorm);
        Row(pnlEbAdv, "Freq search ± (Hz)", fs);
        Row(pnlEbAdv, "Time search ± (s)", ts);
        Row(pnlEbAdv, "List size / norm.", ln);
        Row(pnlEbAdv, "Known message", txtKnown);
        _tips.SetToolTip(nuSearch, "Search ± this many Hz around the carrier. Refined automatically to 1/(4 x message length).");
        _tips.SetToolTip(nuStep, "Coarse frequency step (Hz). A fine pass follows around the best candidates.");
        _tips.SetToolTip(nuTSearch, "Search ± this many seconds around the start time.");
        _tips.SetToolTip(nuTStep, "Start-time search step (s).");
        _tips.SetToolTip(nuList, "List decoding (as ebnaut -L): if the best path fails the CRC, try this many next-best messages. 0 = off.");
        _tips.SetToolTip(nuNorm, "Amplitude normalisation (as ebnaut -a): divide each symbol by the mean level over this many symbols. 0 = off.");
        _tips.SetToolTip(txtKnown, "Optional: the expected message. Correlates it against the recording to diagnose a failed decode.");
    }

    /// <summary>Q65 settings: all in the Q65 block of the decoder area.</summary>
    void BuildQ65Settings()
    {
        txtJt9 = new TextBox { Width = 140, Text = _cfg.Jt9Path };
        var bJt9 = new Button { Text = "...", Width = 28, Height = 23 };
        bJt9.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "jt9.exe|jt9.exe", FileName = txtJt9.Text };
            if (d.ShowDialog(this) == DialogResult.OK) { txtJt9.Text = d.FileName; ApplyQ65(); }
        };
        nuQ65Depth = Num(1, 3, 0, 1); nuQ65Depth.Width = 45; nuQ65Depth.Value = Clamp(nuQ65Depth, _cfg.Q65Depth);
        chkQ65Keep = new CheckBox { Text = "Keep WAVs", AutoSize = true, Checked = _cfg.Q65KeepWav, Margin = new Padding(8, 4, 0, 0) };
        lblQ65Status = new Label { AutoSize = true, MaximumSize = new Size(240, 0), Text = "Q65: not running" };
        var jp = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        jp.Controls.Add(txtJt9); jp.Controls.Add(bJt9);
        var dk = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        dk.Controls.Add(nuQ65Depth); dk.Controls.Add(chkQ65Keep);
        Row(pnlQ65, "Depth (1-3)", dk);
        Row(pnlQ65, "jt9.exe", jp);
        Row(pnlQ65, "", lblQ65Status);
        _tips.SetToolTip(txtJt9, "WSJT-X's jt9.exe, used to decode each Q65 period.");
        _tips.SetToolTip(nuQ65Depth, "jt9 decoding depth: 3 is the most thorough.");
        _tips.SetToolTip(chkQ65Keep, "Keep the 12 kHz WAV file of each period (in the recording folder, q65 subfolder).");

        EventHandler ch = (_, _) => ApplyQ65();
        txtJt9.Leave += ch; cbQ65Sub.SelectedIndexChanged += ch; cbQ65Tr.SelectedIndexChanged += ch;
        nuQ65Freq.ValueChanged += ch; nuQ65Tol.ValueChanged += ch; nuQ65Depth.ValueChanged += ch; chkQ65Keep.CheckedChanged += ch;
        _q65.Log += m => Ui(() => LogMsg(m));
        _q65.Decoded += (start, list) => Ui(() =>
        {
            foreach (var d in list)
            {
                LogMsg($"  >>> Q65: \"{d.Message}\"  S/N {d.SnrDb} dB  DT {d.Dt:0.0} s  {d.FreqHz:0} Hz");
                AddDecodeRow(start, d.Message, d.SnrDb, d.FreqHz - (double)nuCarrier.Value, d.FreqHz, d.Dt, $"Q65-{_q65.PeriodSec}{_q65.SubMode}");
            }
            if (list.Count > 0) _tabs.SelectedTab = _pgDecodes;
        });
        ApplyQ65();
    }
    void ApplyQ65()
    {
        if (chkDecQ65 == null || txtJt9 == null) return;
        _q65.Enabled = chkDecQ65.Checked;
        _q65.Jt9Path = txtJt9.Text.Trim();
        _q65.SubMode = cbQ65Sub.SelectedItem?.ToString() ?? "A";
        _q65.PeriodSec = int.TryParse(cbQ65Tr.SelectedItem?.ToString(), out var tr) ? tr : 300;
        _q65.FreqHz = (double)nuQ65Freq.Value;
        _q65.TolHz = (double)nuQ65Tol.Value;
        _q65.Depth = (int)nuQ65Depth.Value;
        _q65.KeepWav = chkQ65Keep.Checked;
        _q65.WorkDir = Path.Combine(string.IsNullOrWhiteSpace(txtRecDir?.Text) ? Path.GetTempPath() : txtRecDir.Text, "q65");
    }

    void UpdateQ65Status()
    {
        if (lblQ65Status == null) return;
        if (!_q65.Enabled) { lblQ65Status.Text = "Q65: off"; return; }
        if (!File.Exists(_q65.Jt9Path)) { lblQ65Status.Text = $"Q65: jt9.exe not found at {_q65.Jt9Path}"; return; }
        if (_rx == null) { lblQ65Status.Text = "Q65: waiting for capture to start"; return; }
        if (_rx.OutRate % Q65Runner.OutRate != 0) { lblQ65Status.Text = "Q65: needs a sample rate that is a multiple of 12 kHz (48 or 96 kHz)"; return; }
        if (!_rx.PpsLocked) { lblQ65Status.Text = "Q65: waiting for PPS lock"; return; }
        long ps = _q65.CurrentPeriodStart;
        string per = ps == long.MinValue ? "--" : DateTime.UnixEpoch.AddSeconds(ps).ToString("HH:mm:ss");
        lblQ65Status.Text = $"Q65-{_q65.PeriodSec}{_q65.SubMode} at {_q65.FreqHz:0} Hz ±{_q65.TolHz:0}: period {per}Z, {_q65.SecondsCollected}/{_q65.PeriodSec} s collected{(_q65.Busy ? ", decoding previous period..." : "")}";
    }

    // ---------------- GPS module tab ----------------

    Label lblTp, lblGpsId, lblSats;
    bool _detecting;

    TabPage BuildGpsTab()
    {
        var pg = new TabPage("GPS module") { AutoScroll = true };
        var cols = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        var flow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(8) };
        lblSats = new Label { AutoSize = true, Font = new Font("Consolas", 10), Margin = new Padding(8, 12, 12, 8) };
        _tips.SetToolTip(lblSats, "Using = in the position/time solution, Signal = being received, Visible = above the horizon. " +
            "Best and Mean are signal strengths: about 35 dB-Hz and up is good.");
        cols.Controls.Add(lblSats); cols.Controls.Add(flow);
        var bDetect = new Button { Text = "Detect module", AutoSize = true };
        lblGpsId = new Label { AutoSize = true, MaximumSize = new Size(520, 0), Font = new Font("Segoe UI", 11, FontStyle.Bold), Margin = new Padding(0, 8, 0, 4), Text = "Module: not yet identified" };
        lblTp = new Label { AutoSize = true, MaximumSize = new Size(520, 0) };
        _tips.SetToolTip(bDetect, "Sends identification queries for u-blox (UBX MON-VER), MediaTek ($PMTK605), CASIC/AT6558 ($PCAS06,0) and SiRF ($PSRF125), " +
            "and reports which one answers. Runs automatically when the GPS port opens.");
        // u-blox timepulse width (as vlfrx-tools vtubx -P): ~2 ms suits centroid timing with an RC-shaped PPS
        var tpRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        tpRow.Controls.Add(bDetect);
        nuTpMs = Num(0.1m, 500, 1, 0.5m); nuTpMs.Width = 60; nuTpMs.Value = 2;
        var bTpWrite = new Button { Text = "Write u-blox PPS", AutoSize = true };
        var bTpSave = new Button { Text = "Save to GPS", AutoSize = true };
        tpRow.Controls.Add(new Label { Text = "u-blox PPS width (ms):", AutoSize = true, Margin = new Padding(12, 8, 4, 0) });
        tpRow.Controls.Add(nuTpMs); tpRow.Controls.Add(bTpWrite); tpRow.Controls.Add(bTpSave);
        // buttons first, then the write/save result, so both show without scrolling
        flow.Controls.Add(tpRow); flow.Controls.Add(lblTp); flow.Controls.Add(lblGpsId);
        bTpWrite.Click += async (_, _) => await WriteUbloxPpsAsync();
        bTpSave.Click += async (_, _) =>
        {
            if (!_nmea.Identity.StartsWith("u-blox")) { lblTp.Text = "Save is for u-blox modules - run Detect module first."; return; }
            if (MessageBox.Show(this, "Save the u-blox module's current configuration (including the PPS) to its battery-backed memory / flash?",
                    "Save GPS config", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            try
            {
                if (!EnsureGpsPort()) return;
                _nmea.SendUbx(0x06, 0x09, _nmea.IsUbloxM10 ? Ubx.SaveConfigPayloadM10() : Ubx.SaveConfigPayload());
                lblTp.Text = "Save sent...";
                lblTp.Text = await WaitAckAsync(0x06, 0x09) switch
                {
                    true => "Saved." + (_nmea.IsUbloxM10 ? " Without flash memory on the module, this lasts only while its backup battery holds." : ""),
                    false => "The module rejected the save.",
                    _ => "No answer to the save - check the wire from the adapter TX to the GPS RX."
                };
            }
            catch (Exception ex) { lblTp.Text = "Save failed: " + ex.Message; }
        };
        pg.Controls.Add(cols);
        bDetect.Click += async (_, _) => await DetectModuleAsync();
        _nmea.UbxMessage += m => Ui(() => LogMsg(m));
        return pg;
    }

    /// <summary>Query the module with all three vendors' identification commands and report what answers.</summary>
    async Task DetectModuleAsync()
    {
        if (_detecting) return;
        _detecting = true;
        try
        {
            if (!EnsureGpsPort()) return;
            _nmea.ClearIdentity();
            long bytesBefore = _nmea.BytesReceived;
            lblGpsId.Text = "Module: detecting...";
            LogMsg("Detecting GPS module...");
            _nmea.SendUbx(0x0A, 0x04, Array.Empty<byte>());        // u-blox MON-VER
            await Task.Delay(300);
            _nmea.SendNmea(Mtk.QueryFirmware);                       // MediaTek $PMTK605
            await Task.Delay(300);
            _nmea.SendNmea("PCAS06,0");                              // CASIC firmware/product info
            await Task.Delay(300);
            _nmea.SendNmea("PSRF125");                               // SiRF software version ($PSRF195 reply)
            for (int i = 0; i < 20 && _nmea.Identity == ""; i++) await Task.Delay(150);
            await Task.Delay(500);                                   // collect any further identity lines

            string result;
            if (_nmea.Identity != "") result = _nmea.Identity;
            else if (_nmea.BytesReceived == bytesBefore) result = "no data from the port: check COM port, baud rate and the GPS TX wire";
            else if (double.IsNaN(_nmea.LastAnyArrival)) result = "data is arriving but isn't readable: wrong baud rate? Try 9600, or 38400 for a u-blox M10.";
            else result = $"no reply to any query (u-blox, MediaTek, CASIC, SiRF). NMEA style: {(_nmea.NmeaStyle == "" ? "unknown" : _nmea.NmeaStyle)}. " +
                          "Most likely the USB-serial adapter TX -> GPS RX wire is not connected, so the module never hears the queries.";
            lblGpsId.Text = "Module: " + (_nmea.Board != "" ? _nmea.Board + "\n" : "") + result;
            LogMsg("GPS module: " + result);
        }
        catch (Exception ex) { lblGpsId.Text = "Module: detect failed - " + ex.Message; LogMsg("GPS detect failed: " + ex.Message); }
        finally { _detecting = false; }
    }

    NumericUpDown nuTpMs;
    ComboBox cbPpsMode;

    /// <summary>Program a u-blox timepulse: 1 Hz, rising edge on the UTC second, given width, only when locked.</summary>
    async Task WriteUbloxPpsAsync()
    {
        if (!_nmea.Identity.StartsWith("u-blox")) { lblTp.Text = "This is for u-blox modules - run Detect module first."; return; }
        try
        {
            if (!EnsureGpsPort()) return;
            double ms = (double)nuTpMs.Value;
            var c = Ubx.TimepulseConfig.OnePps(0, false, true, 50);
            c.PulseLenLockedUs = (uint)Math.Round(ms * 1000);       // fractional ms allowed
            // The M10 has no CFG-TP5: it takes the same settings as configuration items
            bool m10 = _nmea.IsUbloxM10;
            byte setId = m10 ? (byte)0x8A : (byte)0x31, getId = m10 ? (byte)0x8B : (byte)0x31;
            _nmea.SendUbx(0x06, setId, m10 ? Ubx.BuildTpValset(c) : Ubx.BuildTp5(c));
            LogMsg($"u-blox{(m10 ? " M10" : "")} PPS, sending {ms} ms: " + c);
            lblTp.Text = $"Sent: 1 PPS, {ms} ms, rising edge on the UTC second. Reading back...";
            if (await WaitAckAsync(0x06, setId) == false) { lblTp.Text = "The module rejected the PPS setting - see Debug."; return; }
            _nmea.ClearTp5();
            _nmea.SendUbx(0x06, getId, m10 ? Ubx.PollTpValgetPayload() : Array.Empty<byte>());   // read back; reply shows in Debug
            for (int i = 0; i < 15 && _nmea.LastTp5 == null; i++) await Task.Delay(100);
            lblTp.Text = _nmea.LastTp5 != null ? "Module reports: " + _nmea.LastTp5 + ". Press Save to GPS to keep it after power-off."
                                               : "No read-back reply - check Debug for ACK/NAK.";
        }
        catch (Exception ex) { lblTp.Text = "Write failed: " + ex.Message; }
    }

    /// <summary>Wait for the module to accept (true) or reject (false) a UBX message; null if it doesn't answer.</summary>
    async Task<bool?> WaitAckAsync(byte cls, byte id)
    {
        for (int i = 0; i < 15 && _nmea.AckFor(cls, id) == null; i++) await Task.Delay(100);   // u-blox: within one second
        return _nmea.AckFor(cls, id);
    }

    bool EnsureGpsPort()
    {
        if (_nmea.IsOpen) return true;
        string port = cbPort.SelectedItem?.ToString();
        if (string.IsNullOrEmpty(port) || port == "(none)") { MessageBox.Show(this, "Select the GPS serial port first"); return false; }
        _nmea.Open(port, int.Parse(cbBaud.SelectedItem.ToString()));
        LogMsg($"Opened {port}");
        return true;
    }
    static GroupBox Group(string title, out TableLayoutPanel t)
    {
        var g = new GroupBox { Text = title, Width = 372, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6) };
        t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        g.Controls.Add(t);
        return g;
    }

    static TableLayoutPanel SubTable()
    {
        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return t;
    }

    static void SpanRow(TableLayoutPanel t, Control c)
    {
        int r = t.RowCount++;
        t.Controls.Add(c, 0, r); t.SetColumnSpan(c, 2);
    }

    static void Row(TableLayoutPanel t, string label, Control c)
    {
        int r = t.RowCount++;
        t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 0, 0) }, 0, r);
        t.Controls.Add(c, 1, r);
    }

    static ComboBox Combo() => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };

    static NumericUpDown Num(decimal min, decimal max, int dec, decimal inc) =>
        new() { Minimum = min, Maximum = max, DecimalPlaces = dec, Increment = inc, Width = 170, ThousandsSeparator = false };

    static decimal Clamp(NumericUpDown n, double v) => Math.Clamp((decimal)v, n.Minimum, n.Maximum);

    // ---------------- settings ----------------

    void LoadSettingsToUi()
    {
        cbRate.SelectedItem = _cfg.SampleRate.ToString(); if (cbRate.SelectedIndex < 0) cbRate.SelectedIndex = 1;
        cbBaud.SelectedItem = _cfg.Baud.ToString(); if (cbBaud.SelectedIndex < 0) cbBaud.SelectedIndex = 1;
        chkSwap.Checked = _cfg.SwapChannels;
        nuOffset.Value = Clamp(nuOffset, _cfg.LabelOffset);
        chkInvert.Checked = false; chkAutoScale.Checked = true;
        nuSmooth.Value = Clamp(nuSmooth, _cfg.SmoothSeconds);
        nuCentre.Value = Clamp(nuCentre, (_cfg.FMin + _cfg.FMax) / 2); nuSpan.Value = Clamp(nuSpan, Math.Max(1, Math.Round(_cfg.FMax - _cfg.FMin)));
        cbFft.SelectedItem = _cfg.FftSize.ToString(); if (cbFft.SelectedIndex < 0) cbFft.SelectedItem = "65536";
        cbOverlap.SelectedItem = _cfg.Overlap; if (cbOverlap.SelectedIndex < 0) cbOverlap.SelectedItem = "50%";

        nuDbMin.Value = Clamp(nuDbMin, _cfg.DbMin); nuDbMax.Value = Clamp(nuDbMax, _cfg.DbMax);
        nuCarrier.Value = Clamp(nuCarrier, _cfg.CarrierHz);
        nuSym.Value = Clamp(nuSym, Math.Max(1, Math.Round(_cfg.SymbolPeriod)));
        nuChars.Value = Clamp(nuChars, _cfg.Chars);
        cbCode.SelectedItem = _cfg.Code; if (cbCode.SelectedIndex < 0) cbCode.SelectedItem = "8K19A";
        nuCrc.Value = Clamp(nuCrc, _cfg.CrcLen);
        SetStart(_cfg.StartUtc < dtStart.MinDate ? DateTime.UtcNow.Date : _cfg.StartUtc);
        nuRepeat.Value = Clamp(nuRepeat, _cfg.RepeatMin);
        nuSearch.Value = Clamp(nuSearch, _cfg.SearchHz);
        nuStep.Value = Clamp(nuStep, _cfg.SearchStepHz);
        nuTSearch.Value = Clamp(nuTSearch, _cfg.TimeSearchSec); nuTStep.Value = Clamp(nuTStep, _cfg.TimeStepSec);
        cbDecim.SelectedItem = _cfg.Decimation.ToString(); if (cbDecim.SelectedIndex < 0) cbDecim.SelectedItem = "1";
        wf.ZoomLevel = _cfg.ZoomLevel;
        txtRecDir.Text = _cfg.RecordDir;
        Program.CrashDir = _cfg.RecordDir;
        chkRecWav.Checked = _cfg.RecordWav; chkRecBb.Checked = _cfg.RecordBaseband;
        nuRetain.Value = Clamp(nuRetain, _cfg.RetainHours);
        nuSlot.Value = Clamp(nuSlot, _cfg.BasebandSlotMin);
        wf.MarkerHz = (double)nuCarrier.Value;
        ApplyDisplay();
        UpdateBinLabel();
        UpdateDuration();
    }

    void SaveSettings()
    {
        if (cbDevice.SelectedIndex >= 0 && cbDevice.SelectedIndex < _devices.Count)
        {
            _cfg.AudioDevice = _devices[cbDevice.SelectedIndex].Name;
            _cfg.AudioDeviceId = _devices[cbDevice.SelectedIndex].Id;
        }
        _cfg.InputSource = StreamSelected ? "Stream" : "Soundcard";
        _cfg.SampleRate = int.Parse(cbRate.SelectedItem?.ToString() ?? "48000");
        _cfg.SerialPort = cbPort.SelectedItem?.ToString() ?? "";
        if (txtStream != null) _cfg.StreamAddress = txtStream.Text.Trim();
        _cfg.Baud = int.Parse(cbBaud.SelectedItem?.ToString() ?? "9600");
        _cfg.InvertPps = chkInvert.Checked; _cfg.SwapChannels = chkSwap.Checked; _cfg.LabelOffset = (int)nuOffset.Value; _cfg.SmoothSeconds = (int)nuSmooth.Value;
        _cfg.FMin = (double)nuCentre.Value - (double)nuSpan.Value / 2; _cfg.FMax = (double)nuCentre.Value + (double)nuSpan.Value / 2;
        _cfg.FftSize = int.Parse(cbFft.SelectedItem?.ToString() ?? "65536");
        _cfg.Overlap = cbOverlap.SelectedItem?.ToString() ?? "50%"; _cfg.AutoScale = chkAutoScale.Checked;
        _cfg.DbMin = (double)nuDbMin.Value; _cfg.DbMax = (double)nuDbMax.Value;
        _cfg.CarrierHz = (double)nuCarrier.Value; _cfg.SymbolPeriod = (double)nuSym.Value;
        _cfg.Chars = (int)nuChars.Value; _cfg.Code = cbCode.SelectedItem?.ToString() ?? "8K19A";
        _cfg.CrcLen = (int)nuCrc.Value; _cfg.StartUtc = StartUtc(); _cfg.RepeatMin = (double)nuRepeat.Value;
        _cfg.SearchHz = (double)nuSearch.Value; _cfg.SearchStepHz = (double)nuStep.Value;
        _cfg.RecordDir = txtRecDir.Text; _cfg.RecordWav = chkRecWav.Checked; _cfg.RecordBaseband = chkRecBb.Checked;
        _cfg.RetainHours = (double)nuRetain.Value;
        _cfg.ListSize = (int)nuList.Value; _cfg.NormSymbols = (int)nuNorm.Value;
        _cfg.Q65Enabled = chkDecQ65.Checked; _cfg.EbNautEnabled = chkDecEb.Checked; _cfg.EbAdvancedOpen = pnlEbAdv.Visible; _cfg.Jt9Path = txtJt9.Text.Trim(); _cfg.Q65SubMode = cbQ65Sub.SelectedItem?.ToString() ?? "A";
        _cfg.Q65Period = _q65.PeriodSec; _cfg.Q65FreqHz = (double)nuQ65Freq.Value; _cfg.Q65TolHz = (double)nuQ65Tol.Value;
        _cfg.Q65Depth = (int)nuQ65Depth.Value; _cfg.Q65KeepWav = chkQ65Keep.Checked;
        _cfg.TimeSearchSec = (double)nuTSearch.Value; _cfg.TimeStepSec = (double)nuTStep.Value;
        _cfg.Decimation = DecimD; _cfg.ZoomLevel = wf.ZoomLevel; _cfg.PpsCentroid = cbPpsMode.SelectedIndex == 1;
        _cfg.BasebandSlotMin = (int)nuSlot.Value;
        _cfg.Save();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveSettings();
        StopCapture();
        _devWatch?.Dispose();
        _nmea.Dispose();
        base.OnFormClosing(e);
    }

    /// <summary>Sample rate list = the rate the selected soundcard runs at in Windows (shared mode; resampling is
    /// refused, so no other rate would open). The note under it gives the other rates the card supports,
    /// which need its default format changing in Windows, and warns about mono or unusable rates.</summary>
    void UpdateRates()
    {
        if (Running || cbDevice.SelectedIndex < 0 || cbDevice.SelectedIndex >= _devices.Count) return;
        string keep = cbRate.SelectedItem?.ToString();
        WasapiRawCapture.FormatInfo f = null;
        try { f = WasapiRawCapture.GetFormat(_devices[cbDevice.SelectedIndex].Id); }
        catch (Exception ex) { LogMsg($"Could not read the format of '{cbDevice.SelectedItem}': {ex.Message}"); }
        cbRate.Items.Clear();
        if (f == null)
        {
            cbRate.Items.AddRange(AllRates);
            cbRate.SelectedItem = keep; if (cbRate.SelectedIndex < 0) cbRate.SelectedIndex = 1;
            lblRate.Text = "Couldn't read the soundcard's format (unplugged? try Refresh)";
            lblRate.ForeColor = Color.Firebrick;
            _tips.SetToolTip(lblRate, null);
            return;
        }
        cbRate.Items.Add(f.Rate.ToString());
        cbRate.SelectedIndex = 0;
        var warn = new List<string>();
        if (f.Rate % BasebandStore.BinsPerSec != 0) warn.Add($"{f.Rate} Hz can't be used (needs a multiple of 100)");
        if (f.Channels < 2) warn.Add("MONO input: needs stereo (L = signal, R = PPS)");
        string also = f.OtherRates.Count > 0 ? $"Also supports {string.Join(", ", f.OtherRates)} Hz" : "";
        lblRate.Text = warn.Count > 0 ? string.Join(". ", warn) : (also != "" ? also + " (change with Sound settings)" : "");
        lblRate.ForeColor = warn.Count > 0 ? Color.Firebrick : Color.DimGray;
        _tips.SetToolTip(lblRate, $"Only the rate the soundcard runs at in Windows works: Windows resampling would spoil the PPS timing. " +
            $"To use another rate, click Sound settings..., select {cbDevice.SelectedItem} > Properties > Advanced > Default Format, then Apply. The list here updates by itself.");
        _tips.SetToolTip(cbRate, _tips.GetToolTip(lblRate));
    }

    bool _refreshing;

    /// <summary>
    /// Before Start: a mono input (no separate R channel for the PPS) or a rate that isn't a multiple of
    /// 100 Hz is switched in Windows to 2 channel, 16 bit (at its rate, or 48000 Hz), as one would under
    /// Sound settings > device > Properties > Advanced. False if it's still unusable.
    /// </summary>
    bool FixDeviceFormat()
    {
        var dev = _devices[cbDevice.SelectedIndex];
        WasapiRawCapture.FormatInfo f;
        try { f = WasapiRawCapture.GetFormat(dev.Id); }
        catch (Exception ex) { LogMsg($"Couldn't read the format of '{dev.Name}' (0x{ex.HResult:X8}): {ex.Message}"); return true; }   // let the open report the problem
        bool rateOk = f.Rate % BasebandStore.BinsPerSec == 0;
        if (f.Channels >= 2 && rateOk) return true;

        int rate = rateOk ? f.Rate : 48000;
        string why = f.Channels < 2 ? "is set to 1 channel (mono)" : $"runs at {f.Rate} Hz";
        LogMsg($"'{dev.Name}' {why} in Windows: setting its default format to 2 channel, 16 bit, {rate} Hz...");
        short bits = 16;
        try
        {
            bits = WasapiRawCapture.StereoBits(dev.Id, rate);
            LogMsg(bits == 0 ? $"  driver does not report stereo at {rate} Hz (exclusive-mode check); trying anyway"
                             : $"  driver supports stereo, {bits} bit, at {rate} Hz");
            if (bits == 0) bits = 16;
        }
        catch (Exception ex) { LogMsg("  stereo check failed: " + ex.Message); }
        try
        {
            WasapiRawCapture.SetStereoFormat(dev.Id, rate, bits);
            // Windows applies it asynchronously: wait for the new format to show
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(100);
                f = WasapiRawCapture.GetFormat(dev.Id);
                if (f.Channels >= 2 && f.Rate == rate) break;
            }
        }
        catch (Exception ex) { LogMsg($"  Windows refused the change (0x{ex.HResult:X8}): {ex.Message}"); }
        if (f.Channels < 2) LogMsg($"  after the change Windows still reports {f.Channels} channel(s), {f.Rate} Hz");

        if (f.Channels >= 2 && f.Rate % BasebandStore.BinsPerSec == 0)
        {
            LogMsg($"  done: '{dev.Name}' is now {f.Rate} Hz, {f.Channels} channels (Windows setting changed for all programs)");
            return true;
        }
        LogMsg($"  '{dev.Name}' {why} and Windows wouldn't change it: falling back to exclusive mode. " +
               "To use shared mode again, set Sound settings > device > Properties > Advanced to \"2 channel, 16 bit, 48000 Hz\".");
        return false;
    }

    void ShowDeviceWarning(string text)
    {
        lblDev.Text = text;
        ShowRow(lblDev, text != "" && !StreamSelected);
    }

    /// <summary>A soundcard chosen by the user: remember it at once (by ID and name), not only on exit.</summary>
    void DeviceChosen()
    {
        UpdateRates();
        if (_refreshing || cbDevice.SelectedIndex < 0 || cbDevice.SelectedIndex >= _devices.Count) return;
        _cfg.AudioDevice = _devices[cbDevice.SelectedIndex].Name;
        _cfg.AudioDeviceId = _devices[cbDevice.SelectedIndex].Id;
        _cfg.Save();
        ShowDeviceWarning("");
    }

    void RefreshDevices()
    {
        // The card to keep: the one selected now, else the saved one (ID first: names can repeat or change)
        string wantId = _cfg.AudioDeviceId, wantName = _cfg.AudioDevice;
        if (cbDevice.SelectedIndex >= 0 && cbDevice.SelectedIndex < _devices.Count)
        { wantId = _devices[cbDevice.SelectedIndex].Id; wantName = _devices[cbDevice.SelectedIndex].Name; }

        _refreshing = true;
        cbDevice.Items.Clear();
        try { _devices = WasapiRawCapture.Devices(); } catch (Exception ex) { _devices = new(); LogMsg("Device list failed: " + ex.Message); }
        foreach (var d in _devices) cbDevice.Items.Add(d.Name);
        // drop-down list wide enough for the longest name
        int listW = cbDevice.Width;
        foreach (var d in _devices) listW = Math.Max(listW, TextRenderer.MeasureText(d.Name, cbDevice.Font).Width + SystemInformation.VerticalScrollBarWidth + 8);
        cbDevice.DropDownWidth = Math.Min(listW, 600);
        _tips.SetToolTip(cbDevice, cbDevice.SelectedItem?.ToString());
        int pick = -1;
        if (!string.IsNullOrEmpty(wantId)) pick = _devices.FindIndex(d => d.Id == wantId);
        if (pick < 0 && !string.IsNullOrEmpty(wantName))
            pick = _devices.FindIndex(d => string.Equals(d.Name, wantName, StringComparison.OrdinalIgnoreCase));
        // settings from versions before 1.2 hold the WinMM name, cut to 31 characters: match on its start
        if (pick < 0 && wantName?.Length == 31)
            pick = _devices.FindIndex(d => d.Name.StartsWith(wantName, StringComparison.OrdinalIgnoreCase));
        bool missing = pick < 0 && !string.IsNullOrEmpty(wantName);
        if (pick < 0 && _devices.Count > 0) pick = 0;
        cbDevice.SelectedIndex = pick;
        _refreshing = false;

        if (_devices.Count == 0) ShowDeviceWarning("No soundcard inputs found");
        else if (missing)
        {
            ShowDeviceWarning($"'{wantName}' not found: check the soundcard below");
            LogMsg($"Saved soundcard '{wantName}' is not connected; '{cbDevice.SelectedItem}' selected instead. Choose the right one before Start.");
        }
        else ShowDeviceWarning("");
        UpdateRates();

        string curPort = cbPort.SelectedItem?.ToString() ?? _cfg.SerialPort;
        cbPort.Items.Clear();
        cbPort.Items.Add("(none)");
        foreach (var p in System.IO.Ports.SerialPort.GetPortNames().OrderBy(p => p)) cbPort.Items.Add(p);
        cbPort.SelectedItem = curPort;
        if (cbPort.SelectedIndex < 0) cbPort.SelectedIndex = 0;
        UpdateInputMode();
    }

    /// <summary>The TCP stream brings its own UTC timing and sample rate: no COM port, baud or rate to choose.</summary>
    void UpdateInputMode()
    {
        if (txtStream == null || cbPort == null) return;
        bool tcp = StreamSelected, run = Running;
        txtStream.Enabled = tcp && !run;
        cbRate.Enabled = cbPort.Enabled = cbBaud.Enabled = cbDevice.Enabled = !tcp && !run;
        cbSource.Enabled = !run;
        ShowRow(txtStream, tcp); ShowRow(cbDevice, !tcp); ShowRow(cbRate, !tcp); ShowRow(lblRate, !tcp); ShowRow(btnSoundCpl, !tcp); ShowRow(lblDev, !tcp && lblDev.Text != ""); ShowRow(cbPort, !tcp); ShowRow(cbBaud, !tcp);
    }

    /// <summary>Show or hide a Row() control together with its label.</summary>
    static void ShowRow(Control c, bool show)
    {
        c.Visible = show;
        if (c.Parent is TableLayoutPanel t && t.GetControlFromPosition(0, t.GetRow(c)) is Label l) l.Visible = show;
    }

    void StartStream()
    {
        if (!VtStreamInput.TryParse(txtStream.Text, out var host, out var port)) { MessageBox.Show(this, "Enter the stream as host:port, e.g. 192.168.1.85:42001"); return; }
        (string format, int rate, int chans) info;
        Cursor = Cursors.WaitCursor;
        try { info = VtStreamInput.Probe(host, port); }
        catch (Exception ex) { LogMsg($"Stream {host}:{port}: {ex.Message}"); MessageBox.Show(this, $"Can't read the stream at {host}:{port}:\n{ex.Message}"); return; }
        finally { Cursor = Cursors.Default; }
        int rate = info.rate;
        if (rate <= 0 || rate % BasebandStore.BinsPerSec != 0) { MessageBox.Show(this, $"Stream sample rate {rate} Hz is not a multiple of 100"); return; }
        LogMsg($"Stream {host}:{port}: {info.format}, {info.chans} ch, {rate} Hz (UTC timing from the stream; COM port not used)");

        _rx = new Receiver(rate, null) { StreamTimed = true, SmoothSeconds = (int)nuSmooth.Value };
        SetupReceiver();
        var rx = _rx; int procErrors = 0;
        _vt = new VtStreamInput(host, port);
        _vt.Log += m => Ui(() => LogMsg(m));
        _vt.Data += (s, n, t0, r, brk) =>
        {
            try { rx.FeedTimed(s, n, t0, r, brk); }
            catch (Exception ex)
            {
                if (++procErrors <= 5) Program.WriteCrash("stream processing (caught)", ex);
                Ui(() => LogMsg("Processing error: " + ex.Message));
            }
            _monitor?.Write(s, n);
        };
        _vt.Start();
        _cfg.StreamAddress = txtStream.Text.Trim();
        btnStart.Text = "Stop"; btnStart.BackColor = Color.FromArgb(250, 200, 200);
        UpdateInputMode();
        ApplyListen();
        SaveSettings();
    }

    // ---------------- listening ----------------
    Button btnListen; TrackBar tbListen; Label lblListenDb;
    bool _listen;                       // speaker button: off at every start of the program
    volatile AudioMonitor _monitor;     // fed from the capture thread

    void ShowListen()
    {
        btnListen.Text = ((char)(_listen ? 0xE767 : 0xE74F)).ToString();      // speaker / muted speaker
        btnListen.ForeColor = _listen ? Color.FromArgb(0, 95, 184) : Color.Gray;
        btnListen.BackColor = _listen ? Color.FromArgb(205, 228, 250) : SystemColors.ControlLightLight;
        lblListenDb.Text = $"{tbListen.Value:+0;-0;0} dB";
        tbListen.Enabled = lblListenDb.Enabled = _listen;
    }

    /// <summary>Start or stop playback to match the speaker button and whether the receiver is running.</summary>
    void ApplyListen()
    {
        var old = _monitor; _monitor = null;
        old?.Dispose();
        if (_listen && Running && _rx != null)
        {
            try
            {
                var m = new AudioMonitor((int)_rx.NominalRate, _vt != null ? 1.0 : 0.15) { GainDb = tbListen.Value };
                m.Failed += ex => Ui(() => { if (_monitor == m) { LogMsg("Playback stopped: " + ex.Message); _listen = false; ApplyListen(); } });
                _monitor = m;
            }
            catch (Exception ex)
            {
                _listen = false;
                LogMsg("Can't play on the default output: " + ex.Message);
                MessageBox.Show(this, "Can't play on Windows' default output:\n" + ex.Message, "OpticalBeaconRx", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        ShowListen();
    }

    /// <summary>Common wiring for a new Receiver (soundcard or stream).</summary>
    void SetupReceiver()
    {
        _rx.CarrierHz = (double)nuCarrier.Value;
        _rx.Log += m => Ui(() => LogMsg(m));
        _rx.SpectrumLine += (db, hz) => Ui(() =>
        {
            if (wide.Visible) { wide.FMax = hz * db.Length; wide.AddLine(db, hz); }
            if (DecimD == 1) wf.AddLine(db, hz);
        });
        ApplyDisplay(); ApplyRecording();
        ApplyQ65(); _rx.Q65 = _q65;
        _rx.DecimatedLine += (db, hz, st) => Ui(() => { if (DecimD > 1) wf.AddLine(db, hz, st); });
        OnDecimationChanged();
        wf.Clear();
    }

    // ---------------- capture ----------------

    void StartCapture()
    {
        if (StreamSelected) { StartStream(); return; }
        if (cbDevice.SelectedIndex < 0) { MessageBox.Show(this, "No soundcard selected"); return; }
        // If Windows' default format can't be made stereo, fall back to exclusive mode (direct to the driver)
        bool exclusive = !FixDeviceFormat();
        int rate;
        if (exclusive) rate = int.TryParse(cbRate.SelectedItem?.ToString(), out int rr) && rr % BasebandStore.BinsPerSec == 0 ? rr : 48000;
        else
        {
            UpdateRates();          // the format may have been changed in Windows since the device was chosen
            rate = int.Parse(cbRate.SelectedItem.ToString());
        }
        if (rate % BasebandStore.BinsPerSec != 0) { MessageBox.Show(this, "Sample rate must be a multiple of 100"); return; }

        string port = cbPort.SelectedItem?.ToString();
        if (!string.IsNullOrEmpty(port) && port != "(none)")
        {
            try
            {
                _nmea.Open(port, int.Parse(cbBaud.SelectedItem.ToString())); LogMsg($"Opened {port}");
                _ = Task.Delay(2000).ContinueWith(_ => Ui(() => _ = DetectModuleAsync()));   // identify once data is flowing
            }
            catch (Exception ex) { LogMsg($"Serial open failed: {ex.Message}"); }
        }

        _rx = new Receiver(rate, _nmea) { LabelOffset = (int)nuOffset.Value, PpsInvert = chkInvert.Checked, SwapChannels = chkSwap.Checked, PpsMinLevel = (double)nuPpsMin.Value, SmoothSeconds = (int)nuSmooth.Value,
                               PpsCentroid = cbPpsMode?.SelectedIndex == 1,
                               NoPps = string.IsNullOrEmpty(port) || port == "(none)" };
        if (_rx.NoPps) LogMsg("COM port (none): running without GPS/PPS. Time comes from the PC clock and the soundcard is assumed to run at exactly " +
                              $"{rate} Hz, so carrier frequency is only as accurate as the soundcard crystal and decode timing as good as the PC clock (keep it NTP-synced).");
        SetupReceiver();

        try
        {
            string devId = _devices[cbDevice.SelectedIndex].Id;
            if (!exclusive)
            {
                // the shared open can still find mono (e.g. the format read failed): try it, fall back if refused
                var probe = new WasapiRawCapture(devId, rate);
                try { probe.Start(); probe.Stop(); }
                catch (Exception ex)
                {
                    LogMsg("Shared-mode open failed: " + ex.Message + " Trying exclusive mode.");
                    exclusive = true;
                }
            }
            if (exclusive)
                LogMsg($"Opening '{cbDevice.SelectedItem}' in exclusive mode (direct to the driver, stereo {rate} Hz). " +
                       "Other programs can't use this input while OpticalBeaconRx is running.");
            _wave = new WasapiRawCapture(devId, rate, exclusive);
            var rx = _rx;
            int procErrors = 0;
            _wave.DataAvailable += (l, r, frames) =>
            {
                double now = NmeaReader.Now;
                try { rx.Feed(l, r, frames, now); }
                catch (Exception ex)
                {
                    if (++procErrors <= 5) Program.WriteCrash("audio processing (caught)", ex);
                    Ui(() => LogMsg("Processing error: " + ex.Message));
                }
                _monitor?.Write(rx.SwapChannels ? r : l, frames);
            };
            _wave.Stopped += ex => { if (ex != null) Ui(() => LogMsg("Audio stopped: " + ex.Message)); };
            _wave.Start();
            LogMsg($"Capturing '{cbDevice.SelectedItem}' ({_wave.FormatText}), L=signal, R=PPS");
            if (_wave.RawActive && _wave.RawSupported != false)
                LogMsg("Windows audio effects bypassed (raw capture stream)");
            else
                LogMsg("WARNING: this device/driver does not offer raw capture, so Windows audio effects may still be applied. " +
                       "Turn them off in Sound settings > " + cbDevice.SelectedItem + " > Audio enhancements: Off.");
        }
        catch (Exception ex)
        {
            LogMsg("Audio open failed: " + ex.Message);
            _wave?.Dispose(); _wave = null; _rx = null; _nmea.Close();
            MessageBox.Show(this, $"Couldn't open '{cbDevice.SelectedItem}':\n{ex.Message}\n\n" +
                (exclusive ? "Exclusive mode was refused: close other programs using this input, and check Sound settings > device > Properties > " +
                             "Advanced > \"Allow applications to take exclusive control\". Or set Default Format there to \"2 channel, 16 bit, 48000 Hz\"."
                           : "See the Debug tab for details."),
                "OpticalBeaconRx", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        btnStart.Text = "Stop"; btnStart.BackColor = Color.FromArgb(250, 200, 200);
        UpdateInputMode();
        ApplyListen();
        SaveSettings();
    }

    void StopCapture()
    {
        if (_wave != null)
        {
            try { _wave.Stop(); } catch { }
            _wave = null;
            LogMsg("Stopped");
        }
        if (_vt != null)
        {
            try { _vt.Stop(); } catch { }
            _vt = null;
            LogMsg("Stream stopped");
        }
        ApplyListen();      // stops playback; the button keeps its setting for the next Start
        _rx?.CloseFiles();
        _nmea.Close();
        btnStart.Text = "Start"; btnStart.BackColor = Color.FromArgb(200, 240, 200);
        UpdateInputMode();
    }

    void ApplyDisplay()
    {
        if (wf == null) return;
        // the view follows the decimation: full band at 1, otherwise exactly the decimated span around the LO
        // the full range follows the decimation; the +/- buttons on the spectrum zoom in around the LO
        double lo = (double)nuCarrier.Value;   // the view follows the box immediately; the baseband LO follows on leaving it
        if (_rx != null) _rx.DecCentreHz = lo;
        if (DecimD > 1) wf.SetRange(lo - DecRate / 2, lo + DecRate / 2, lo);
        else wf.SetRange(0, BaseRate / 2, lo);
        wf.AutoScale = chkAutoScale.Checked;
        if (wide != null) { wide.HighlightMin = wf.FMin; wide.HighlightMax = wf.FMax; wide.MarkerHz = wf.MarkerHz; wide.Invalidate(); }
        nuDbMin.Enabled = nuDbMax.Enabled = !chkAutoScale.Checked;
        if (!chkAutoScale.Checked) { wf.DbMin = (float)nuDbMin.Value; wf.DbMax = (float)nuDbMax.Value; }
        if (_rx != null)
        {
            _rx.FftSize = DecimD == 1 ? FftN : 16384;
            _rx.DecFftSize = FftN;
            _rx.SpectrumOverlap = OverlapFraction;
        }
        wf.Invalidate();
    }

    void ApplyCarrier()
    {
        if (_rx == null || Math.Abs(_rx.CarrierHz - (double)nuCarrier.Value) < 1e-9) return;
        if (_rx.Store.Count > 0 &&
            MessageBox.Show(this, "Changing the carrier clears the buffered baseband. Continue?", "Carrier", MessageBoxButtons.YesNo) != DialogResult.Yes)
        {
            nuCarrier.Value = Clamp(nuCarrier, _rx.CarrierHz);
            return;
        }
        _rx.CarrierHz = (double)nuCarrier.Value;
        LogMsg($"Baseband LO set to {_rx.CarrierHz} Hz");
    }

    void ApplyRecording()
    {
        if (_rx == null) return;
        _rx.RecordDir = txtRecDir.Text;
        _rx.RecordWav = chkRecWav.Checked;
        _rx.RecordBaseband = chkRecBb.Checked;
        _rx.RetainHours = (double)nuRetain.Value;
        _rx.BasebandSlotSec = (int)nuSlot.Value * 60;
    }

    void SaveBuffered()
    {
        if (_rx == null || _rx.Store.Count == 0) { MessageBox.Show(this, "No baseband buffered"); return; }
        using var d = new SaveFileDialog { Filter = "EbNaut baseband|*.ebb", FileName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}Z_{_rx.CarrierHz:0.###}Hz.ebb" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _rx.Store.Save(d.FileName);
        LogMsg($"Saved {_rx.Store.Count} s of baseband to {d.FileName}");
    }

    // ---------------- status / scheduling ----------------

    /// <summary>Message start: date picker + hour + minute (seconds always 0).</summary>
    DateTime StartUtc() => DateTime.SpecifyKind(dtStart.Value.Date.AddHours((int)nuStartH.Value).AddMinutes((int)nuStartM.Value), DateTimeKind.Utc);

    void SetStart(DateTime t)
    {
        dtStart.Value = t.Date;
        nuStartH.Value = t.Hour;
        nuStartM.Value = t.Minute;
    }

    static DateTime NextWholeMinuteUtc()
    {
        var n = DateTime.UtcNow;
        return new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute, 0, DateTimeKind.Utc).AddMinutes(1);
    }

    double MessageDuration(out string err)
    {
        err = null;
        try
        {
            var c = new EbNautCodec(cbCode.SelectedItem?.ToString() ?? "8K19A", (int)nuChars.Value, (int)nuCrc.Value);
            return c.Nsymbols * (double)nuSym.Value;
        }
        catch (Exception ex) { err = ex.Message; return 0; }
    }

    void UpdateDuration()
    {
        if (lblDuration == null || cbCode.SelectedItem == null) return;
        double d = MessageDuration(out var err);
        if (err != null) { lblDuration.Text = err; return; }
        var c = new EbNautCodec(cbCode.SelectedItem.ToString(), (int)nuChars.Value, (int)nuCrc.Value);
        lblDuration.Text = $"{c.Nsymbols} sym, {TimeSpan.FromSeconds(d):hh\\:mm\\:ss}, ends {StartUtc().AddSeconds(d):HH:mm:ss}Z";
    }

    void OnTimer()
    {
        if (_rx != null)
        {
            string utc = _rx.PpsLocked ? DateTime.UnixEpoch.AddSeconds(_rx.LastLabel).ToString("yyyy-MM-dd HH:mm:ss") : "--";
            string nmeaPh = double.IsNaN(_rx.NmeaPhase) ? "--" : $"{_rx.NmeaPhase * 1000:0} ms";
            string diff = double.IsNaN(_rx.LabelMinusPc) ? "--" : $"{_rx.LabelMinusPc:+0.000;-0.000} s";
            var span = _rx.Store.Span();
            string warn = (!double.IsNaN(_rx.NmeaPhase) && (_rx.NmeaPhase < 0.05 || _rx.NmeaPhase > 0.95)) ? "  [NMEA near PPS edge: check UTC adjust]" : "";
            if (!_rx.StreamTimed && !double.IsNaN(_rx.LabelMinusPc) && Math.Abs(_rx.LabelMinusPc) > 0.7) warn += "  [UTC label differs from PC clock]";
            if (_rx.ChannelsIdentical) warn += "  [MONO INPUT: right channel is a copy of left]";
            string jit = double.IsNaN(_rx.EdgeJitterUs) ? "--" : $"{_rx.EdgeJitterUs:0}";
            string gps = _nmea.FixQuality > 0 ? $"GPS {(_nmea.FixMode == "" ? "fix" : _nmea.FixMode)}, {_nmea.SatsUsed} sats" : _nmea.SentenceCount > 0 ? "GPS no fix" : "GPS --";
            string ppsPart = _rx.StreamTimed
                ? $"STREAM {(_vt?.Connected == true ? "" : "connecting ")}{_vt?.Host}:{_vt?.Port} {(_vt?.Format.StartsWith("raw") == true ? "raw" : "vorbis")}   Fs {_rx.MeasuredRate:0.000} Hz   UTC {utc}{(double.IsNaN(_rx.LabelMinusPc) ? "" : $" ({-_rx.LabelMinusPc:0.0} s behind)")}"
                : _rx.NoPps
                ? $"NO PPS   Fs {_rx.NominalRate:0} Hz (nominal, not measured)   UTC {utc} (PC clock)"
                : $"PPS {(_rx.PpsLocked ? "LOCKED" : "no lock")}   Fs {_rx.MeasuredRate:0.000} Hz ({(_rx.MeasuredRate / _rx.NominalRate - 1) * 1e6:+0.0;-0.0} ppm, jitter {jit} us)   UTC {utc} ({_rx.TimeSource})   {gps}";
            lblStatus.StatusText =
                $"{ppsPart}\n" +
                $"{BinText()}   buffer {_rx.Store.Count} s{(_rx.BasebandRecording ? "   REC" : "")}";
            CarrierText();   // still measured once a minute for the log, not shown
            lblStatus.Warning = warn.Trim();
            if (lblPpsDetail != null)
                lblPpsDetail.Text =
                    $"edges {_rx.PpsCount}  spike {_rx.PpsLevel:0.000}{(_rx.PpsNegative ? " (neg)" : "")}  L {_rx.LevelL:0.000} R {_rx.LevelR:0.000}  fit {_rx.RateFitSeconds}s  NMEA {_nmea.SentenceCount} msgs, {nmeaPh} after PPS  label-PC {diff}\n" +
                    _nmea.StatusText(NmeaReader.Now);
            UpdateSlotProgress();
            UpdateLineProgress();
            UpdateQ65Status();
            scopePanel?.Invalidate();
        }
        else { lblStatus.StatusText = "Stopped"; lblStatus.Warning = ""; UpdateSlotProgress(); wf.Progress = double.NaN; UpdateBanner(); }


        if (lblSats != null)
        {
            string st = _nmea.SatelliteText(NmeaReader.Now);
            if (lblSats.Text != st) lblSats.Text = st;
        }

        // progress and auto decode
        double dur = MessageDuration(out _);
        DateTime start = _nextAutoStart ?? StartUtc();
        double el = (DateTime.UtcNow - start).TotalSeconds;
        lblProgress.Text = el < 0 ? $"Starts in {TimeSpan.FromSeconds(-el):hh\\:mm\\:ss}"
                         : el < dur ? $"Receiving: {100 * el / dur:0.0}%"
                         : "Message complete";
        if (_decoding && _decCts != null && !_decCts.IsCancellationRequested)
            lblProgress.Text = $"Decoding: {_decStage}, {(DateTime.UtcNow - _decStarted).TotalSeconds:0} s";

        if (chkDecEb.Checked && chkAuto.Checked && _nextAutoStart.HasValue && !_decoding && dur > 0 &&
            DateTime.UtcNow > _nextAutoStart.Value.AddSeconds(dur + 5 + (double)nuSmooth.Value))
        {
            var s = _nextAutoStart.Value;
            double rep = (double)nuRepeat.Value;
            if (rep > 0) { _nextAutoStart = s.AddMinutes(rep); while (_nextAutoStart.Value.AddSeconds(dur + 5 + (double)nuSmooth.Value) < DateTime.UtcNow) _nextAutoStart = _nextAutoStart.Value.AddMinutes(rep); }
            else { _nextAutoStart = null; chkAuto.Checked = false; }
            _ = DecodeAsync(s, null);
        }
    }

    // ---------------- decoding ----------------

    async Task DecodeFileAsync()
    {
        // several files may be selected (a message can span slot files / resync fragments)
        using var d = new OpenFileDialog { Filter = "EbNaut baseband|*.ebb", Multiselect = true, InitialDirectory = txtRecDir.Text };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var st = new BasebandStore();
        foreach (var fn in d.FileNames)
        {
            try
            {
                var one = BasebandStore.Load(fn);
                if (st.Count > 0 && Math.Abs(one.CarrierHz - st.CarrierHz) > 1e-6) { LogMsg($"Skip {Path.GetFileName(fn)}: LO {one.CarrierHz} Hz differs"); continue; }
                st.MergeFrom(one);
            }
            catch (Exception ex) { LogMsg($"Load failed {Path.GetFileName(fn)}: {ex.Message}"); }
        }
        if (st.Count == 0) return;
        var sp = st.Span();
        LogMsg($"Loaded {st.Count} s from {d.FileNames.Length} file(s), LO {st.CarrierHz} Hz, " +
               $"{DateTime.UnixEpoch.AddSeconds(sp.first):yyyy-MM-dd HH:mm:ss} to {DateTime.UnixEpoch.AddSeconds(sp.last + 1):HH:mm:ss} UTC");
        await DecodeAsync(StartUtc(), st);
    }

    Label lblBin;

    ComboBox cbOverlap; Label lblOverlap;
    double OverlapFraction => (cbOverlap?.SelectedItem?.ToString() ?? "50%") switch
    {
        "0%" => 0, "25%" => 0.25, "75%" => 0.75, "87.5%" => 0.875, "93.75%" => 0.9375, _ => 0.5
    };
    CheckBox chkWide; ComboBox cbDecim; Label lblDecim;
    WaterfallControl wide;

    /// <summary>Selected decimation: 1 = full-band real spectrum; >1 = complex spectrum of span Fs/D centred on the LO.</summary>
    int DecimD => int.TryParse((cbDecim?.SelectedItem?.ToString() ?? "1").Split(' ')[0], out var v) ? v : 1;
    int FftN => int.TryParse(cbFft?.SelectedItem?.ToString(), out var v) ? v : 65536;
    double BaseRate => _rx?.MeasuredRate ?? (double.TryParse(cbRate?.SelectedItem?.ToString(), out var r) ? r : 48000);
    double DecRate => (_rx?.OutRate ?? BaseRate) / (double)DecimD;

    /// <summary>Apply decimation / FFT size to the receiver and keep the view inside the available span.</summary>
    void OnDecimationChanged()
    {
        if (cbDecim == null) return;
        int d = DecimD;
        wf.Clear();
        if (_rx != null)
        {
            _rx.Decimation = d;
            _rx.DecFftSize = FftN;
            _rx.FftSize = d == 1 ? FftN : 16384;            // full-band FFT still feeds the 0 - Fs/2 strip
        }
        ApplyDisplay();
        UpdateBinLabel();
        UpdateBanner();
    }

    /// <summary>Show how far the current spectrum line has been built (% of the samples it needs).</summary>

    void UpdateLineProgress()
    {
        if (lblOverlap == null || _rx == null) return;
        double p = Math.Clamp(DecimD > 1 ? _rx.DecProgress : _rx.SpectrumProgress, 0, 1);
        lblOverlap.Text = $"line {p * 100:0}%";
        // the bar only appears for slow lines (> 6 s between lines)
        double period = DecimD > 1 ? _rx.DecLineSeconds : _rx.SpectrumLineSeconds;
        wf.Progress = period > 6 ? p : double.NaN;
        UpdateBanner();
    }

    /// <summary>Banner over the spectrum whenever the view is not producing live data, and why.</summary>
    void UpdateBanner()
    {
        string b = "";
        if (_rx == null) b = "Capture stopped";
        else if (DecimD > 1 && !_rx.DecHasLine)
            b = $"Collecting first FFT ({_rx.DecProgress * 100:0}%)";
        wf.Banner = b;
    }

    string BinText()
    {
        int n = FftN, d = DecimD;
        double fs = d > 1 ? DecRate : BaseRate, bin = fs / n;
        string bins = bin < 1 ? $"{bin * 1000:0.00} mHz" : $"{bin:0.00} Hz";
        double dur = n / fs;
        string ds = dur >= 120 ? $"{dur / 60:0.0} min" : $"{dur:0.#} s";
        return d > 1 ? $"decim {d} (span {fs:0.#} Hz), FFT {n}: {bins} bins, {ds} per FFT"
                     : $"FFT {n}: {bins} bins, {ds} per FFT";
    }

    /// <summary>Show FFT bin width / duration and the decimated span next to the controls.</summary>
    void UpdateBinLabel()
    {
        if (lblBin == null || cbFft.SelectedItem == null) return;
        double fs = DecimD > 1 ? DecRate : BaseRate, bin = fs / FftN, dur = FftN / fs;
        lblBin.Text = (bin < 1 ? $"{bin * 1000:0.0} mHz" : $"{bin:0.00} Hz") + (dur >= 120 ? $", {dur / 60:0.0} min" : $", {dur:0.#} s");
        if (lblDecim != null) lblDecim.Text = DecimD > 1 ? $"span {DecRate:0.#} Hz" : "full band";
    }
    Button btnStopDecode;
    CancellationTokenSource _decCts;
    volatile string _decStage = ""; int _decWork; DateTime _decStarted;
    TabControl _tabs;
    TabPage _pgQuality;
    QualityPlot qualityPlot;
    sealed record QualityInfo(string Title, DateTime Start, double Duration, List<EbNautCodec.QualityBlock> Blocks);
    TabPage _pgDecodes;
    ListView lvDecodes;

    void AddDecodeRow(DateTime msgStart, string text, double ebn0, double df, double carrier, double dt, string code, object tag = null)
    {
        var it = new ListViewItem(new[]
        {
            DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"), msgStart.ToString("yyyy-MM-dd HH:mm:ss"), text,
            ebn0.ToString("0.0"), df.ToString("+0.0000;-0.0000"), carrier.ToString("0.0000"), dt.ToString("+0.00;-0.00"), code
        });
        it.Tag = tag;
        lvDecodes.Items.Insert(0, it);   // newest first
        try
        {
            string dir = string.IsNullOrWhiteSpace(txtRecDir.Text) ? Path.GetTempPath() : txtRecDir.Text;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "ebnaut_decodes.txt"),
                string.Join("\t", it.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text)) + Environment.NewLine);
        }
        catch { }
    }

    async Task DecodeAsync(DateTime startUtc, BasebandStore store)
    {
        if (_decoding) { LogMsg("Decoder busy"); return; }

        EbNautCodec codec;
        try { codec = new EbNautCodec(cbCode.SelectedItem.ToString(), (int)nuChars.Value, (int)nuCrc.Value); }
        catch (Exception ex) { LogMsg("Bad decoder settings: " + ex.Message); return; }

        double sym = (double)nuSym.Value;
        double start = (startUtc - DateTime.UnixEpoch).TotalSeconds;
        double dur = codec.Nsymbols * sym;
        double tRange0 = (double)nuTSearch.Value;

        // How much of the message can exist yet (decode pressed before the end -> the rest is padded)
        double nowUtc = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        double elapsed = Math.Clamp(nowUtc - start, 0, dur);
        if (elapsed <= 0) { LogMsg("Message has not started yet - nothing to decode."); return; }

        // Use the live buffer if it holds what has been received; otherwise load recorded .ebb files from the folder
        if (store == null)
        {
            store = _rx?.Store;
            double lo = _rx?.CarrierHz ?? (double)nuCarrier.Value;
            if (store == null || store.CountPresent(start, elapsed) < 0.9 * elapsed - 20)   // -20 s: PPS smoothing latency
            {
                LogMsg($"Message not fully in memory, loading recorded baseband from {txtRecDir.Text} (LO {lo} Hz)...");
                var files = await Task.Run(() => BasebandStore.LoadFolder(txtRecDir.Text, start - tRange0 - 2, dur + 2 * tRange0 + 4, lo, null));
                if (store != null) files.MergeFrom(store);
                store = files;
            }
        }
        int present = store.CountPresent(start, dur);
        if (present < Math.Min(0.5 * dur, 0.1 * dur + 10))
        {
            LogMsg($"Only {present} of {Math.Ceiling(dur)} s of the message are available (buffer or recordings) - not decoding. Check the start time, LO frequency and recording folder.");
            return;
        }
        if (present < dur - 1)
        {
            double pct = 100.0 * present / dur;
            LogMsg(elapsed < dur
                ? $"  Early decode: {pct:0}% of the message received ({present} of {Math.Ceiling(dur)} s); the remaining {Math.Ceiling(dur - present)} s are padded with zeros (erasures)."
                : $"  {Math.Ceiling(dur - present)} s of the message missing; padded with zeros (erasures).");
        }

        double baseOff = (double)nuCarrier.Value - store.CarrierHz;
        double range = (double)nuSearch.Value, step = Math.Max(1e-6, (double)nuStep.Value);
        string code = cbCode.SelectedItem.ToString();

        _decoding = true; btnDecode.Enabled = btnDecodeFile.Enabled = false;
        _decCts = new CancellationTokenSource(); var ct = _decCts.Token;
        _decWork = 0; _decStage = "loading"; _decStarted = DateTime.UtcNow;
        btnStopDecode.Enabled = true;
        LogMsg($"Decoding {startUtc:yyyy-MM-dd HH:mm:ss}Z  {code} N={codec.Nchars} CRC{codec.CrcLen} S={sym}s  {codec.Nsymbols} symbols, carrier {nuCarrier.Value} Hz" +
               (range > 0 ? $", search ±{range} Hz step {step}" : ""));
        double tRange = (double)nuTSearch.Value, tStep = Math.Max(0.01, (double)nuTStep.Value);
        string known = txtKnown.Text.Trim();
        int listSize = (int)nuList.Value, normWin = (int)nuNorm.Value;
        if (normWin > 1) LogMsg($"  amplitude normalisation over {normWin} symbols");
        if (tRange > 0) LogMsg($"  start-time search ±{tRange} s step {tStep} s");
        try
        {
            var (results, missing, grid, knownRes) = await Task.Run(() =>
            {
                // symbols, optionally amplitude-normalised (ebnaut -a)
                System.Numerics.Complex[] Syms(double st0, double s, int n, double df, out int m)
                {
                    var a = store.Symbols(st0, s, n, df, out m);
                    return normWin > 1 ? EbNautCodec.Normalise(a, normWin) : a;
                }
                int nf = (int)Math.Round(range / step), nt = (int)Math.Round(tRange / tStep);
                // 1) cheap BPSK screening over the (time, freq) grid: |sum a^2| / sum |a|^2
                var cells = new List<(double dt, double df, double score)>();
                _decStage = "screening";
                int miss = 0;
                for (int it = -nt; it <= nt; it++)
                    for (int iF = -nf; iF <= nf; iF++)
                    {
                        double dt = it * tStep, df = baseOff + iF * step;
                        ct.ThrowIfCancellationRequested(); _decWork++; var a = Syms(start + dt, sym, codec.Nsymbols, df, out int m);
                        if (it == 0 && iF == 0) miss = m;
                        System.Numerics.Complex s2 = 0; double p = 0;
                        foreach (var z in a) { s2 += z * z; p += z.Magnitude * z.Magnitude; }
                        cells.Add((dt, df, p > 0 ? s2.Magnitude / p : 0));
                    }
                // 1b) refine in frequency around the best coarse cells: coherence over the whole message
                //     needs the frequency error well under 1/(4*duration)
                double fine = Math.Min(step, 0.25 / dur);
                if (fine < step)
                {
                    foreach (var c in cells.OrderByDescending(c => c.score).Take(5).ToList())
                        for (double df = c.df - step; df <= c.df + step + 1e-12; df += fine)
                        {
                            ct.ThrowIfCancellationRequested(); _decWork++; var a = Syms(start + c.dt, sym, codec.Nsymbols, df, out _);
                            System.Numerics.Complex s2 = 0; double p = 0;
                            foreach (var z in a) { s2 += z * z; p += z.Magnitude * z.Magnitude; }
                            cells.Add((c.dt, df, p > 0 ? s2.Magnitude / p : 0));
                        }
                }
                // 2) Viterbi on the nominal cell and the best-scoring cells
                var pick = cells.OrderByDescending(c => c.score).Take(25).ToList();
                if (!pick.Any(c => c.dt == 0 && Math.Abs(c.df - baseOff) < 1e-12)) pick.Add(cells.First(c => c.dt == 0 && Math.Abs(c.df - baseOff) < 1e-12));
                var list = new List<(DecodeResult r, double dt, double score)>();
                foreach (var c in pick)
                {
                    ct.ThrowIfCancellationRequested(); _decWork++; var a = Syms(start + c.dt, sym, codec.Nsymbols, c.df, out _);
                    var r = codec.Decode(a, ct); _decStage = $"Viterbi {list.Count + 1}/{pick.Count}";
                    r.FreqOffsetHz = c.df - baseOff;
                    list.Add((r, c.dt, c.score));
                }
                _decStage = "known-message check";
                // 2b) list decoding (ebnaut -L) on the best few candidates if the best path failed everywhere
                if (listSize > 1 && !list.Any(x => x.r.Success))
                {
                    int ci = 0;
                    foreach (var c in pick.OrderByDescending(c => c.score).Take(3))
                    {
                        _decStage = $"list decoding {++ci}/3 (L={listSize})";
                        var a = Syms(start + c.dt, sym, codec.Nsymbols, c.df, out _);
                        var r = codec.DecodeList(a, listSize, ct);
                        if (r != null) { r.FreqOffsetHz = c.df - baseOff; list.Add((r, c.dt, c.score)); break; }
                    }
                }
                // 3) optional known-message correlation over the same grid (wider in time)
                List<(double dt, double df, double corr, double ebn0)> kr = null;
                if (known.Length > 0)
                {
                    double[] cw = codec.EncodeSymbols(known);
                    kr = new();
                    foreach (var cell in cells)
                        {
                            double dt = cell.dt, df = cell.df;
                            ct.ThrowIfCancellationRequested(); _decWork++; var a = Syms(start + dt, sym, codec.Nsymbols, df, out _);
                            System.Numerics.Complex acc = 0; double p = 0;
                            for (int i = 0; i < a.Length; i++) { acc += cw[i] * a[i]; p += a[i].Magnitude * a[i].Magnitude; }
                            double corr = p > 0 ? acc.Magnitude / Math.Sqrt(p * a.Length) : 0;
                            kr.Add((dt, df - baseOff, corr, 0));
                        }
                    kr = kr.OrderByDescending(k => k.corr).Take(5)
                           .Select(k => (k.dt, k.df, k.corr, codec.EstimateEbN0(Syms(start + k.dt, sym, codec.Nsymbols, baseOff + k.df, out _), known)))
                           .ToList();
                }
                return (list, miss, cells.Count, kr);
            }, ct);


            var ok = results.Where(x => x.r.Success).ToList();
            if (ok.Count == 0)
            {
                var best = results.OrderByDescending(x => x.score).First();
                LogMsg($"  No decode ({grid} cells screened; best BPSK score {best.score:0.000} at dt {best.dt:+0.00;-0.00} s df {best.r.FreqOffsetHz:+0.0000;-0.0000} Hz, text '{best.r.Text}')");
            }
            else
            {
                foreach (var g in ok.GroupBy(x => x.r.Text))
                {
                    var b = g.OrderByDescending(x => x.r.EbN0dB).First();
                    LogMsg($"  >>> DECODE: \"{b.r.Text}\"  Eb/N0 {b.r.EbN0dB:0.0} dB  dt {b.dt:+0.00;-0.00} s  df {b.r.FreqOffsetHz:+0.0000;-0.0000} Hz  phase {b.r.RefPhaseDeg:0}°  ({g.Count()} hits){(b.r.ListRank > 1 ? $", list rank {b.r.ListRank}" : "")}");
                    var qAmps = store.Symbols(start + b.dt, sym, codec.Nsymbols, baseOff + b.r.FreqOffsetHz, out _);
                    var qBlocks = codec.Quality(qAmps, b.r.Text, sym, Math.Max(30, Math.Min(120, codec.Nsymbols * sym / 20)));
                    var qi = new QualityInfo($"\"{b.r.Text}\"  {startUtc:yyyy-MM-dd HH:mm}Z  Eb/N0 {b.r.EbN0dB:0.0} dB  ({code}, S={sym}s) - double-click a row in Decodes to view other decodes",
                                             startUtc, codec.Nsymbols * sym, qBlocks);
                    AddDecodeRow(startUtc, b.r.Text, b.r.EbN0dB, b.r.FreqOffsetHz, (double)nuCarrier.Value + b.r.FreqOffsetHz, b.dt, $"{code} N{codec.Nchars} S{sym}", qi);
                    qualityPlot.SetData(qi.Title, qi.Start, qi.Duration, qi.Blocks);
                }
                _tabs.SelectedTab = _pgDecodes;   // bring the messages tab to the front on a decode
            }
            if (knownRes != null)
            {
                LogMsg($"  Known-message '{known}' correlation (1.0 = perfect, ~{1 / Math.Sqrt(codec.Nsymbols):0.00} = noise):");
                foreach (var k in knownRes)
                    LogMsg($"     dt {k.dt:+0.00;-0.00} s  df {k.df:+0.0000;-0.0000} Hz  corr {k.corr:0.000}  Eb/N0 {k.ebn0:0.0} dB");
            }
        }
        catch (OperationCanceledException) { LogMsg($"  Decode stopped by user after {(DateTime.UtcNow - _decStarted).TotalSeconds:0} s"); }
        catch (ArgumentException ex) { LogMsg("Known message: " + ex.Message); }
        catch (Exception ex) { LogMsg("Decode error: " + ex.Message); }
        finally
        {
            _decoding = false; btnDecode.Enabled = btnDecodeFile.Enabled = true;
            btnStopDecode.Enabled = false; btnStopDecode.Text = "Stop";
            _decCts?.Dispose(); _decCts = null;
        }
    }

    string _carrierText = "", _carrierLog = ""; DateTime _carrierAt, _carrierLogAt;

    /// <summary>Carrier offset measured from the UTC-locked baseband over the last 60 s (cached 5 s).</summary>
    string CarrierText()
    {
        if (_rx == null) return "";
        if ((DateTime.UtcNow - _carrierAt).TotalSeconds < 5) return _carrierText;
        _carrierAt = DateTime.UtcNow;
        var sp = _rx.Store.Span();
        if (sp.last < sp.first || _rx.Store.CarrierHz <= 0) return _carrierText = "Carrier --";
        if (_rx.Store.MeasureOffset(Math.Max(sp.first, sp.last - 59), sp.last + 1, out double off, out double snr, out int used))
        {
            _carrierText = snr < -10 ? "Carrier --"
                : $"Carrier {_rx.Store.CarrierHz + off:0.000000} Hz ({off * 1000:+0.000;-0.000} mHz vs LO)";
            int nsec = used;
            double bwWin = 1.0 / nsec;   // noise bandwidth of the whole measurement window
            _carrierLog = $"Carrier vs LO {_rx.Store.CarrierHz} Hz: {off * 1000:+0.000;-0.000} mHz -> {_rx.Store.CarrierHz + off:0.000000} Hz  " +
                          $"(S/N {snr:0.0} dB in 1 Hz, {snr - 10 * Math.Log10(bwWin):0.0} dB in {bwWin * 1000:0.0} mHz / {nsec} s)";
        }
        else _carrierText = "Carrier --";
        if ((DateTime.UtcNow - _carrierLogAt).TotalSeconds >= 60 && _carrierLog != "")
        {
            _carrierLogAt = DateTime.UtcNow;
            LogMsg(_carrierLog + $"  | Fs {_rx.MeasuredRate:0.0000} Hz, jitter {_rx.EdgeJitterUs:0.0} us");
        }
        return _carrierText;
    }

    void UpdateSlotProgress()
    {
        int slot = (int)nuSlot.Value * 60;
        if (_rx == null || !chkRecBb.Checked)
        {
            pbSlot.Value = 0;
            lblSlot.Text = chkRecBb.Checked ? "waiting for capture" : "baseband recording off";
            return;
        }
        // progress through the current UTC-aligned slot, based on the last second written
        long utc = _rx.BasebandRecording ? _rx.BasebandLastUtc + 1 : (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        long start = utc - utc % slot;
        long done = utc - start;
        pbSlot.Value = (int)Math.Clamp(done * 1000 / slot, 0, 1000);
        string range = $"{DateTime.UnixEpoch.AddSeconds(start):HH:mm}-{DateTime.UnixEpoch.AddSeconds(start + slot):HH:mm}Z";
        lblSlot.Text = _rx.BasebandRecording
            ? $"{range}  {done / 60}:{done % 60:00} / {slot / 60}:00\n{Path.GetFileName(_rx.BasebandFile)}"
            : $"{range}  not recording (no PPS lock)";
    }

    /// <summary>Run on the UI thread from a background thread; never throws (window may be closing).</summary>
    void Ui(Action a)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(() => { try { a(); } catch (Exception ex) { Program.WriteCrash("UI callback", ex); } }));
        }
        catch { }
    }

    void LogMsg(string m)
    {
        string line = $"{DateTime.UtcNow:HH:mm:ss}Z {m}";
        txtLog.AppendText(line + Environment.NewLine);
        try
        {
            string dir = string.IsNullOrWhiteSpace(txtRecDir.Text) ? Path.GetTempPath() : txtRecDir.Text;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "opticalbeaconrx.log"), line + Environment.NewLine);
        }
        catch { }
    }
}








