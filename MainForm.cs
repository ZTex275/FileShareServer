using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using FileShareServer;

namespace FileShareServer;

/// <summary>
/// Главное окно FileShareServer: выбор файлов и папок без консоли, ссылки на веб-страницы
/// и список компьютеров в локальной сети с кнопкой обновления.
/// </summary>
public sealed class MainForm : Form
{
    private static readonly Color PageBack = Color.FromArgb(244, 246, 251);
    private static readonly Color CardFill = Color.White;
    private static readonly Color BorderColor = Color.FromArgb(226, 232, 240);
    private static readonly Color PrimaryText = Color.FromArgb(15, 23, 42);
    private static readonly Color MutedText = Color.FromArgb(100, 116, 139);
    private static readonly Color AccentColor = Color.FromArgb(79, 70, 229);
    private static readonly Color AccentHoverColor = Color.FromArgb(67, 56, 202);
    private static readonly Color AccentPressedColor = Color.FromArgb(55, 48, 163);
    private static readonly Color AccentSoftColor = Color.FromArgb(238, 242, 255);
    private static readonly Color SuccessColor = Color.FromArgb(21, 128, 61);
    private static readonly Color DangerColor = Color.FromArgb(185, 28, 28);

    private static readonly Font BaseFont = new("Segoe UI", 9.5f);
    private static readonly Font SmallFont = new("Segoe UI", 9f);
    private static readonly Font SmallMutedFont = new("Segoe UI", 8.5f);
    private static readonly Font CardTitleFont = new("Segoe UI", 12f, FontStyle.Bold);
    private static readonly Font ListFont = new("Segoe UI", 9.5f);
    private static readonly Font LinkFont = new("Segoe UI", 10f);
    private static readonly Font ButtonFont = new("Segoe UI", 9f);
    private static readonly Font PrimaryButtonFont = new("Segoe UI", 9.75f, FontStyle.Bold);

    private readonly ShareCatalog _catalog;
    private readonly UploadStore _uploads;
    private readonly int _initialPort;
    private ShareServer _server;
    private readonly List<ShareItem> _items = [];

    private CancellationTokenSource? _scanCts;
    private bool _scanning;
    private bool _closing;
    private bool _allowClose;
    private bool _serverBusy;
    private string? _primaryRecipientUrl;
    private string? _filesStatusDefaultText;

    private ListView _filesList = null!;
    private Label _filesEmpty = null!;
    private Label _filesStatus = null!;
    private RoundedButton _addFileButton = null!;
    private RoundedButton _addFolderButton = null!;
    private RoundedButton _removeButton = null!;
    private RoundedButton _clearButton = null!;
    private Label _uploadStatus = null!;
    private RoundedButton _openUploadFolderButton = null!;
    private RoundedButton _changeUploadFolderButton = null!;
    private ToolTip _uploadToolTip = null!;

    private Label _serverStatus = null!;
    private NumericUpDown _portInput = null!;
    private RoundedButton _restartButton = null!;
    private FlowLayoutPanel _linksFlow = null!;
    private Label _linksError = null!;
    private RoundedButton _openPageButton = null!;
    private RoundedButton _openAdminButton = null!;
    private RoundedButton _copyLinkButton = null!;
    private System.Windows.Forms.Timer _copyFeedbackTimer = null!;

    private ListView _devicesList = null!;
    private Label _devicesEmpty = null!;
    private Label _devicesStatus = null!;
    private RoundedButton _refreshButton = null!;

    public MainForm(CliOptions options, ShareCatalog catalog)
    {
        _catalog = catalog;
        _uploads = new UploadStore(options.UploadDirectory ?? UploadStore.GetDefaultDirectory());
        _uploads.FileUploaded += OnFileUploaded;
        AppStateStore.Default.SyncUploadedShares(_catalog, _uploads.DirectoryPath);
        _initialPort = options.Port;
        _server = new ShareServer(catalog, options.Port, _uploads);
        _server.ShutdownRequested = RequestShutdownFromWeb;

        InitializeWindow();
        BuildUi();
        RefreshFiles(updateStatus: false);
        UpdateUploadStatusDefault();

        Shown += MainForm_Shown;
        FormClosing += MainForm_FormClosing;
        FormClosed += MainForm_FormClosed;
        KeyDown += MainForm_KeyDown;
    }

    private void InitializeWindow()
    {
        Text = "FileShareServer — передача файлов по локальной сети";
        ClientSize = new Size(1000, 860);
        MinimumSize = new Size(920, 760);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = PageBack;
        ForeColor = PrimaryText;
        Font = BaseFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        AllowDrop = true;
        DoubleBuffered = true;
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.Security.SecurityException)
        {
            // Значок не критичен для работы окна.
        }

        DragEnter += DragEnterHandler;
        DragDrop += DragDropHandler;
    }

    private async void MainForm_Shown(object? sender, EventArgs e)
    {
        await StartInitialServerAsync();
        if (!_closing)
        {
            await RefreshDevicesAsync();
        }
    }

    private async void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        // Сначала корректно останавливаем сервер и только потом закрываем окно:
        // блокировать поток интерфейса ожиданием было бы нельзя, иначе окно зависнет.
        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        try
        {
            _scanCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _copyFeedbackTimer?.Stop();

        try
        {
            await _server.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Окно уже закрывается — просто освобождаем ресурсы.
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private void MainForm_FormClosed(object? sender, FormClosedEventArgs e)
    {
        _uploads.FileUploaded -= OnFileUploaded;
        _copyFeedbackTimer?.Dispose();
        _uploadToolTip?.Dispose();
    }

    private void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F5)
        {
            e.Handled = true;
            TriggerRefreshDevices();
        }
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = PageBack,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 86f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        root.Controls.Add(BuildHeader(), 0, 0);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = PageBack,
            Padding = new Padding(20, 16, 20, 16),
            Margin = Padding.Empty,
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 266f));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 238f));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        content.Controls.Add(BuildFilesCard(), 0, 0);
        content.Controls.Add(BuildLinksCard(), 0, 1);
        content.Controls.Add(BuildNetworkCard(), 0, 2);
        root.Controls.Add(content, 0, 1);

        Controls.Add(root);
    }

    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = AccentColor,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(26, 0, 26, 0),
            Margin = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var titleBlock = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = AccentColor,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Left,
        };

        var title = new Label
        {
            AutoSize = true,
            Text = "FileShareServer",
            Font = new Font("Segoe UI", 19f, FontStyle.Bold),
            ForeColor = Color.White,
            BackColor = AccentColor,
            Margin = Padding.Empty,
        };

        var subtitle = new Label
        {
            AutoSize = true,
            Text = "Передача файлов и папок по локальной сети — получателю нужен только браузер",
            Font = new Font("Segoe UI", 9.5f),
            ForeColor = Color.FromArgb(224, 231, 255),
            BackColor = AccentColor,
            Margin = new Padding(1, 4, 0, 0),
        };

        titleBlock.Controls.Add(title);
        titleBlock.Controls.Add(subtitle);

        var note = new Label
        {
            AutoSize = true,
            Text = "Устанавливать что-либо на другом ПК не нужно",
            Font = new Font("Segoe UI", 9.5f),
            ForeColor = Color.FromArgb(224, 231, 255),
            BackColor = AccentColor,
            Margin = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        header.Controls.Add(titleBlock, 0, 0);
        header.Controls.Add(note, 1, 0);
        return header;
    }

    private Control BuildFilesCard()
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
        var layout = CreateCardLayout(4);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));

        // Заголовок и кнопки выбора
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var title = CreateCardTitle("1. Файлы и папки для передачи");
        var headerButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        _addFileButton = CreateButton("Выбрать файл…", ButtonKind.Secondary);
        _addFileButton.Click += AddFileButton_Click;
        _addFolderButton = CreateButton("Выбрать папку…", ButtonKind.Secondary);
        _addFolderButton.Click += AddFolderButton_Click;
        headerButtons.Controls.Add(_addFileButton);
        headerButtons.Controls.Add(_addFolderButton);

        header.Controls.Add(title, 0, 0);
        header.Controls.Add(headerButtons, 1, 0);

        // Список выбранных путей
        _filesList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = false,
            BorderStyle = BorderStyle.None,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            BackColor = Color.White,
            ForeColor = PrimaryText,
            Font = ListFont,
            ShowItemToolTips = true,
            Margin = Padding.Empty,
        };
        _filesList.Columns.Add("Тип", 78, HorizontalAlignment.Left);
        _filesList.Columns.Add("Путь", 700, HorizontalAlignment.Left);
        _filesList.SelectedIndexChanged += (_, _) => UpdateFileButtons();
        _filesList.Resize += (_, _) => LayoutFileColumns();

        _filesEmpty = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            ForeColor = MutedText,
            Font = BaseFont,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(20),
            Text = "Пока ничего не выбрано.\r\nНажмите «Выбрать файл…» или «Выбрать папку…» либо перетащите файлы и папки в окно.",
            Visible = false,
        };

        var listHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BorderColor,
            Padding = new Padding(1),
            Margin = new Padding(0, 4, 0, 4),
        };
        listHost.Controls.Add(_filesList);
        listHost.Controls.Add(_filesEmpty);
        AttachDropTarget(listHost);
        AttachDropTarget(_filesList);
        AttachDropTarget(_filesEmpty);

        // Нижняя строка: статус и кнопки удаления
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _filesStatus = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallFont,
            Margin = Padding.Empty,
        };

        var footerButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        _removeButton = CreateButton("Убрать", ButtonKind.Secondary);
        _removeButton.Click += RemoveButton_Click;
        _clearButton = CreateButton("Очистить", ButtonKind.Secondary);
        _clearButton.Click += ClearButton_Click;
        footerButtons.Controls.Add(_removeButton);
        footerButtons.Controls.Add(_clearButton);

        footer.Controls.Add(_filesStatus, 0, 0);
        footer.Controls.Add(footerButtons, 1, 0);

        // Строка приёма файлов из браузера
        _uploadToolTip = new ToolTip { AutoPopDelay = 12000, InitialDelay = 350, ReshowDelay = 150 };

        var uploadRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        uploadRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        uploadRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        uploadRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        uploadRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _uploadStatus = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallFont,
            Margin = Padding.Empty,
        };

        _openUploadFolderButton = CreateButton("Открыть папку", ButtonKind.Secondary);
        _openUploadFolderButton.Click += OpenUploadFolderButton_Click;
        _openUploadFolderButton.Margin = new Padding(6, 2, 0, 0);

        _changeUploadFolderButton = CreateButton("Изменить…", ButtonKind.Secondary);
        _changeUploadFolderButton.Click += ChangeUploadFolderButton_Click;
        _changeUploadFolderButton.Margin = new Padding(6, 2, 0, 0);

        uploadRow.Controls.Add(_uploadStatus, 0, 0);
        uploadRow.Controls.Add(_openUploadFolderButton, 1, 0);
        uploadRow.Controls.Add(_changeUploadFolderButton, 2, 0);

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(listHost, 0, 1);
        layout.Controls.Add(footer, 0, 2);
        layout.Controls.Add(uploadRow, 0, 3);
        card.Controls.Add(layout);
        return card;
    }

    private Control BuildLinksCard()
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
        var layout = CreateCardLayout(3);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var title = CreateCardTitle("2. Ссылки для получателей");

        var headerControls = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        _serverStatus = new Label
        {
            AutoSize = true,
            Text = "● Сервер запускается…",
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Margin = new Padding(0, 8, 12, 0),
        };

        var portLabel = new Label
        {
            AutoSize = true,
            Text = "Порт:",
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallFont,
            Margin = new Padding(0, 8, 4, 0),
        };

        _portInput = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = Math.Clamp(_initialPort, 1, 65535),
            Width = 76,
            Font = BaseFont,
            BorderStyle = BorderStyle.FixedSingle,
            TextAlign = HorizontalAlignment.Center,
            BackColor = Color.White,
            ForeColor = PrimaryText,
            Margin = new Padding(0, 4, 0, 0),
        };

        _restartButton = CreateButton("Перезапустить", ButtonKind.Secondary);
        _restartButton.Click += RestartButton_Click;

        headerControls.Controls.Add(_serverStatus);
        headerControls.Controls.Add(portLabel);
        headerControls.Controls.Add(_portInput);
        headerControls.Controls.Add(_restartButton);

        header.Controls.Add(title, 0, 0);
        header.Controls.Add(headerControls, 1, 0);

        var linksHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardFill,
            Margin = new Padding(0, 2, 0, 2),
            Padding = Padding.Empty,
        };

        _linksFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = new Padding(0, 2, 0, 0),
            Visible = false,
        };

        _linksError = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = CardFill,
            ForeColor = DangerColor,
            Font = BaseFont,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(0, 4, 0, 4),
            Visible = false,
        };

        linksHost.Controls.Add(_linksFlow);
        linksHost.Controls.Add(_linksError);

        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var actionButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Left,
        };

        _openPageButton = CreateButton("Открыть страницу", ButtonKind.Secondary, 34);
        _openPageButton.Click += (_, _) =>
        {
            if (_primaryRecipientUrl is not null)
            {
                OpenUrl(_primaryRecipientUrl);
            }
        };

        _openAdminButton = CreateButton("Открыть админ-панель", ButtonKind.Primary, 34);
        _openAdminButton.Click += (_, _) => OpenUrl($"http://localhost:{_server.Port}/admin");

        _copyLinkButton = CreateButton("Копировать ссылку", ButtonKind.Secondary, 34);
        _copyLinkButton.Click += CopyLinkButton_Click;

        actionButtons.Controls.Add(_openPageButton);
        actionButtons.Controls.Add(_openAdminButton);
        actionButtons.Controls.Add(_copyLinkButton);

        var windowHint = new Label
        {
            AutoSize = true,
            Text = "Сервер работает, пока открыто окно",
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallMutedFont,
            Margin = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        actions.Controls.Add(actionButtons, 0, 0);
        actions.Controls.Add(windowHint, 1, 0);

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(linksHost, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        card.Controls.Add(layout);

        _copyFeedbackTimer = new System.Windows.Forms.Timer { Interval = 2200 };
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer.Stop();
            _copyLinkButton.Text = "Копировать ссылку";
            _copyLinkButton.Invalidate();
        };

        return card;
    }

    private Control BuildNetworkCard()
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        var layout = CreateCardLayout(3);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var title = CreateCardTitle("3. Компьютеры в сети");

        var headerControls = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Right,
        };

        _devicesStatus = new Label
        {
            AutoSize = true,
            Text = "Поиск ещё не выполнялся",
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallFont,
            Margin = new Padding(0, 8, 10, 0),
        };

        _refreshButton = CreateButton("Обновить список", ButtonKind.Secondary);
        _refreshButton.Click += (_, _) => TriggerRefreshDevices();

        headerControls.Controls.Add(_devicesStatus);
        headerControls.Controls.Add(_refreshButton);

        header.Controls.Add(title, 0, 0);
        header.Controls.Add(headerControls, 1, 0);

        _devicesList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = false,
            BorderStyle = BorderStyle.None,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            BackColor = Color.White,
            ForeColor = PrimaryText,
            Font = ListFont,
            ShowItemToolTips = true,
            Margin = Padding.Empty,
        };
        _devicesList.Columns.Add("Компьютер", 250, HorizontalAlignment.Left);
        _devicesList.Columns.Add("IP-адрес", 125, HorizontalAlignment.Left);
        _devicesList.Columns.Add("SMB", 110, HorizontalAlignment.Left);
        _devicesList.Columns.Add("Сеть / адаптер", 250, HorizontalAlignment.Left);
        _devicesList.Resize += (_, _) => LayoutDeviceColumns();

        _devicesEmpty = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            ForeColor = MutedText,
            Font = BaseFont,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(20),
            Text = "Список компьютеров загружается…",
        };

        var listHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BorderColor,
            Padding = new Padding(1),
            Margin = new Padding(0, 4, 0, 4),
        };
        listHost.Controls.Add(_devicesList);
        listHost.Controls.Add(_devicesEmpty);

        var hint = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedText,
            BackColor = CardFill,
            Font = SmallMutedFont,
            Margin = Padding.Empty,
            Text = "Обновить список можно кнопкой или клавишей F5. Отправка файла на выбранный ПК — в админ-панели.",
        };

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(listHost, 0, 1);
        layout.Controls.Add(hint, 0, 2);
        card.Controls.Add(layout);
        return card;
    }

    private static TableLayoutPanel CreateCardLayout(int rows)
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = rows,
            BackColor = CardFill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return layout;
    }

    private static Label CreateCardTitle(string text) => new()
    {
        AutoSize = true,
        Text = text,
        Font = CardTitleFont,
        ForeColor = PrimaryText,
        BackColor = CardFill,
        Margin = Padding.Empty,
        Anchor = AnchorStyles.Left,
    };

    private static RoundedButton CreateButton(string text, ButtonKind kind = ButtonKind.Secondary, int height = 32)
    {
        var font = kind == ButtonKind.Primary ? PrimaryButtonFont : ButtonFont;
        var textWidth = TextRenderer.MeasureText(
            text,
            font,
            new Size(2000, 1000),
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;

        var button = new RoundedButton
        {
            Text = text,
            Font = font,
            Width = Math.Max(68, textWidth + 28),
            Height = height,
            Margin = new Padding(6, 0, 0, 0),
        };

        if (kind == ButtonKind.Primary)
        {
            button.FillColor = AccentColor;
            button.HoverColor = AccentHoverColor;
            button.PressedColor = AccentPressedColor;
            button.TextColor = Color.White;
            button.ShowOutline = false;
        }
        else
        {
            button.FillColor = Color.White;
            button.HoverColor = Color.FromArgb(246, 248, 255);
            button.PressedColor = AccentSoftColor;
            button.TextColor = PrimaryText;
            button.OutlineColor = Color.FromArgb(203, 213, 225);
            button.ShowOutline = true;
        }

        return button;
    }

    private async Task StartInitialServerAsync()
    {
        if (_serverBusy || _closing)
        {
            return;
        }

        _serverBusy = true;
        UpdateServerControls();

        try
        {
            await _server.StartAsync();
            if (_closing)
            {
                await _server.StopAsync();
                return;
            }

            ApplyServerRunning();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                ApplyServerError(ex);
            }
        }
        finally
        {
            _serverBusy = false;
            if (!_closing)
            {
                UpdateServerControls();
            }
        }
    }

    private async void RestartButton_Click(object? sender, EventArgs e)
    {
        if (_serverBusy || _closing)
        {
            return;
        }

        var port = (int)_portInput.Value;
        _serverBusy = true;
        UpdateServerControls();

        try
        {
            await _server.StopAsync();
            if (_closing)
            {
                return;
            }

            var nextServer = new ShareServer(_catalog, port, _uploads);
            nextServer.ShutdownRequested = RequestShutdownFromWeb;
            _server = nextServer;
            await nextServer.StartAsync();

            if (_closing)
            {
                await nextServer.StopAsync();
                return;
            }

            ApplyServerRunning();
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                ApplyServerError(ex);
            }
        }
        finally
        {
            _serverBusy = false;
            if (!_closing)
            {
                UpdateServerControls();
            }
        }
    }

    private void UpdateServerControls()
    {
        _restartButton.Enabled = !_serverBusy;
        _restartButton.Text = _serverBusy ? "Запуск…" : "Перезапустить";
        _restartButton.Invalidate();
        _portInput.Enabled = !_serverBusy;
    }

    private void ApplyServerRunning()
    {
        var port = _server.Port;
        _serverStatus.Text = "● Сервер работает";
        _serverStatus.ForeColor = SuccessColor;
        _linksError.Visible = false;
        _linksFlow.Visible = true;
        _openPageButton.Enabled = true;
        _openAdminButton.Enabled = true;
        _copyLinkButton.Enabled = true;
        BuildLinks(port);
    }

    private void ApplyServerError(Exception exception)
    {
        var port = _server.Port;
        _serverStatus.Text = "● Сервер не запущен";
        _serverStatus.ForeColor = DangerColor;
        _linksFlow.Visible = false;
        _linksError.Visible = true;

        if (exception is ServerStartException startException)
        {
            _linksError.Text =
                $"Не удалось запустить сервер на порту {startException.Port}: {startException.Reason}" +
                $"{Environment.NewLine}Скорее всего, порт уже занят. Укажите другой порт в поле «Порт» и нажмите «Перезапустить».";
        }
        else
        {
            _linksError.Text =
                $"Не удалось запустить сервер на порту {port}: {exception.Message}" +
                $"{Environment.NewLine}Укажите другой порт в поле «Порт» и нажмите «Перезапустить».";
        }

        _primaryRecipientUrl = null;
        _openPageButton.Enabled = false;
        _openAdminButton.Enabled = false;
        _copyLinkButton.Enabled = false;
    }

    private void BuildLinks(int port)
    {
        DisposeLinkControls();
        _linksFlow.SuspendLayout();

        var lanEndpoints = ServerHelpers.GetLanEndpoints(port);
        _primaryRecipientUrl = lanEndpoints.Count > 0 ? lanEndpoints[0].Url : $"http://localhost:{port}/";

        foreach (var endpoint in lanEndpoints)
        {
            AddLink($"{endpoint.Url}   ·   {endpoint.Adapter}", endpoint.Url, "Открыть страницу для получателя в браузере");
        }

        AddLink($"http://localhost:{port}/   ·   на этом компьютере", $"http://localhost:{port}/", "Открыть страницу на этом компьютере");
        AddLink($"http://localhost:{port}/admin   ·   админ-панель (отправка на другие ПК)", $"http://localhost:{port}/admin", "Открыть локальную админ-панель");

        _linksFlow.ResumeLayout();
    }

    private void AddLink(string text, string url, string toolTip)
    {
        var link = new LinkLabel
        {
            AutoSize = true,
            Text = text,
            Font = LinkFont,
            LinkColor = AccentColor,
            ActiveLinkColor = AccentHoverColor,
            VisitedLinkColor = AccentColor,
            LinkBehavior = LinkBehavior.HoverUnderline,
            BackColor = CardFill,
            Margin = new Padding(0, 1, 0, 2),
            Cursor = Cursors.Hand,
            UseMnemonic = false,
            TabStop = true,
        };
        link.LinkClicked += (_, _) => OpenUrl(url);
        _linksFlow.Controls.Add(link);
    }

    private void DisposeLinkControls()
    {
        var old = _linksFlow.Controls.Cast<Control>().ToArray();
        _linksFlow.Controls.Clear();
        foreach (var control in old)
        {
            control.Dispose();
        }
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Не удалось открыть ссылку:{Environment.NewLine}{url}{Environment.NewLine}{ex.Message}",
                "FileShareServer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void CopyLinkButton_Click(object? sender, EventArgs e)
    {
        if (_primaryRecipientUrl is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_primaryRecipientUrl);
            _copyLinkButton.Text = "Скопировано";
            _copyLinkButton.Invalidate();
            _copyFeedbackTimer.Stop();
            _copyFeedbackTimer.Start();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(
                this,
                "Не удалось скопировать ссылку в буфер обмена. Попробуйте ещё раз.",
                "FileShareServer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void RequestShutdownFromWeb()
    {
        if (_closing || IsDisposed)
        {
            return;
        }

        try
        {
            if (IsHandleCreated)
            {
                BeginInvoke(Close);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private void UpdateUploadStatusDefault()
    {
        var directory = _uploads.DirectoryPath;
        _uploadStatus.ForeColor = MutedText;
        _uploadStatus.Text = $"Приём из браузера: {directory}";
        _uploadToolTip.SetToolTip(
            _uploadStatus,
            $"Файлы, загруженные из браузера, сохраняются в папку:{Environment.NewLine}{directory}");
        _uploadToolTip.SetToolTip(_openUploadFolderButton, "Открыть папку с загруженными файлами в Проводнике");
        _uploadToolTip.SetToolTip(_changeUploadFolderButton, "Выбрать другую папку для файлов из браузера");
    }

    private void OnFileUploaded(UploadedFile file)
    {
        if (_closing || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                if (_closing || IsDisposed)
                {
                    return;
                }

                _uploadStatus.ForeColor = SuccessColor;
                _uploadStatus.Text = $"Получено из браузера: {file.SavedName} ({ServerHelpers.FormatBytes(file.Bytes)})";
                _uploadToolTip.SetToolTip(
                    _uploadStatus,
                    $"Файл сохранён:{Environment.NewLine}{file.FullPath}");
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Окно уже закрывается.
        }
    }

    private void OpenUploadFolderButton_Click(object? sender, EventArgs e)
    {
        try
        {
            var directory = _uploads.DirectoryPath;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(
                this,
                $"Не удалось открыть папку:{Environment.NewLine}{_uploads.DirectoryPath}{Environment.NewLine}{ex.Message}",
                "FileShareServer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void ChangeUploadFolderButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Папка для файлов, загруженных из браузера",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            SelectedPath = _uploads.DirectoryPath,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(dialog.SelectedPath);
            _uploads.SetDirectory(dialog.SelectedPath);
            AppStateStore.Default.SyncUploadedShares(_catalog, _uploads.DirectoryPath);
            RefreshFiles(updateStatus: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(
                this,
                $"Не удалось выбрать папку:{Environment.NewLine}{dialog.SelectedPath}{Environment.NewLine}{ex.Message}",
                "FileShareServer",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        UpdateUploadStatusDefault();
    }

    private void AddFileButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Выберите файлы для передачи",
            Multiselect = true,
            CheckFileExists = true,
            Filter = "Все файлы (*.*)|*.*",
            RestoreDirectory = true,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            AddPaths(dialog.FileNames);
        }
    }

    private void AddFolderButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Выберите папку для передачи",
            ShowNewFolderButton = false,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            AddPaths([dialog.SelectedPath]);
        }
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var lastError = (string?)null;

        foreach (var path in paths)
        {
            var status = _catalog.TryAdd(path, out _, out var error);
            switch (status)
            {
                case AddShareStatus.Added:
                    added++;
                    break;
                case AddShareStatus.Duplicate:
                    lastError = "Этот путь уже есть в списке.";
                    break;
                default:
                    lastError = error is null ? "Не удалось добавить путь." : $"Не удалось добавить: {error}";
                    break;
            }
        }

        RefreshFiles(updateStatus: false);

        if (lastError is not null)
        {
            _filesStatus.ForeColor = DangerColor;
            _filesStatus.Text = added > 0 ? $"Добавлено: {added}. {lastError}" : lastError;
        }
        else if (added > 0)
        {
            _filesStatus.ForeColor = SuccessColor;
            _filesStatus.Text = $"Добавлено: {added}. {_filesStatusDefaultText}";
        }
    }

    private void RemoveButton_Click(object? sender, EventArgs e)
    {
        if (_filesList.SelectedItems.Count == 0)
        {
            return;
        }

        if (_filesList.SelectedItems[0].Tag is not ShareItem item)
        {
            return;
        }

        if (_catalog.Remove(item.Id))
        {
            AppStateStore.Default.RemoveUploadedShare(item.FullPath);
            RefreshFiles(updateStatus: false);
            _filesStatus.ForeColor = MutedText;
            _filesStatus.Text = $"Убрано: {item.Name}";
        }
    }

    private void ClearButton_Click(object? sender, EventArgs e)
    {
        if (_catalog.Count == 0)
        {
            return;
        }

        foreach (var item in _catalog.Snapshot())
        {
            AppStateStore.Default.RemoveUploadedShare(item.FullPath);
        }

        _catalog.Clear();
        RefreshFiles(updateStatus: false);
        _filesStatus.ForeColor = MutedText;
        _filesStatus.Text = "Список очищен — получателю пока нечего скачать.";
    }

    private void RefreshFiles(bool updateStatus = true)
    {
        _items.Clear();
        _items.AddRange(_catalog.Snapshot());

        _filesList.BeginUpdate();
        try
        {
            _filesList.Items.Clear();
            foreach (var item in _items)
            {
                var row = new ListViewItem(item.IsDirectory ? "Папка" : "Файл")
                {
                    Tag = item,
                    ToolTipText = item.FullPath,
                };
                row.SubItems.Add(item.FullPath);
                _filesList.Items.Add(row);
            }
        }
        finally
        {
            _filesList.EndUpdate();
        }

        var empty = _items.Count == 0;
        _filesList.Visible = !empty;
        _filesEmpty.Visible = empty;
        if (empty)
        {
            _filesEmpty.BringToFront();
        }
        else
        {
            _filesList.BringToFront();
            LayoutFileColumns();
        }

        var folders = _items.Count(item => item.IsDirectory);
        var files = _items.Count - folders;
        _filesStatusDefaultText = _items.Count == 0
            ? "Файлы и папки не выбраны — получателю пока нечего скачать."
            : $"Открыто: файлов — {files}, папок — {folders}.";

        if (updateStatus)
        {
            _filesStatus.ForeColor = MutedText;
            _filesStatus.Text = _filesStatusDefaultText;
        }

        UpdateFileButtons();
    }

    private void UpdateFileButtons()
    {
        _removeButton.Enabled = _filesList.Visible && _filesList.SelectedItems.Count > 0;
        _clearButton.Enabled = _items.Count > 0;
    }

    private void LayoutFileColumns()
    {
        if (_filesList.Columns.Count < 2)
        {
            return;
        }

        var width = _filesList.ClientSize.Width;
        if (width <= 0)
        {
            return;
        }

        _filesList.Columns[0].Width = 78;
        _filesList.Columns[1].Width = Math.Max(160, width - _filesList.Columns[0].Width - SystemInformation.VerticalScrollBarWidth - 2);
    }

    private void LayoutDeviceColumns()
    {
        if (_devicesList.Columns.Count < 4)
        {
            return;
        }

        var width = _devicesList.ClientSize.Width;
        if (width <= 0)
        {
            return;
        }

        var ipWidth = 125;
        var smbWidth = 112;
        var networkWidth = Math.Max(150, (int)(width * 0.28));
        var nameWidth = Math.Max(170, width - ipWidth - smbWidth - networkWidth - SystemInformation.VerticalScrollBarWidth - 2);

        _devicesList.Columns[0].Width = nameWidth;
        _devicesList.Columns[1].Width = ipWidth;
        _devicesList.Columns[2].Width = smbWidth;
        _devicesList.Columns[3].Width = Math.Max(130, width - nameWidth - ipWidth - smbWidth - 2);
    }

    private void TriggerRefreshDevices()
    {
        _ = RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        if (_scanning || _closing)
        {
            return;
        }

        _scanning = true;
        _refreshButton.Enabled = false;
        _refreshButton.Text = "Идёт поиск…";
        _refreshButton.Invalidate();
        _devicesStatus.Text = "Поиск компьютеров в сети…";
        _devicesStatus.ForeColor = MutedText;

        if (_devicesList.Items.Count == 0)
        {
            _devicesEmpty.Text = "Ищу компьютеры в сети…\r\nОбычно это занимает несколько секунд.";
            _devicesEmpty.Visible = true;
            _devicesEmpty.BringToFront();
        }

        using var cts = new CancellationTokenSource();
        _scanCts = cts;

        try
        {
            var computers = await NetworkScanner.ScanAsync(cts.Token);
            if (_closing || cts.IsCancellationRequested)
            {
                return;
            }

            RenderDevices(computers);
            _devicesStatus.Text = computers.Count == 0
                ? "Компьютеры не найдены"
                : $"Найдено: {computers.Count}";
            _devicesStatus.ForeColor = MutedText;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Поиск отменён при закрытии окна или новом запуске.
        }
        catch (Exception ex)
        {
            _devicesStatus.Text = "Не удалось выполнить поиск";
            _devicesStatus.ForeColor = DangerColor;
            if (_devicesList.Items.Count == 0)
            {
                _devicesEmpty.Text = $"Не удалось выполнить поиск компьютеров:{Environment.NewLine}{ex.Message}";
                _devicesEmpty.Visible = true;
                _devicesEmpty.BringToFront();
            }
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanCts = null;
            }

            _scanning = false;
            if (!_closing)
            {
                _refreshButton.Enabled = true;
                _refreshButton.Text = "Обновить список";
                _refreshButton.Invalidate();

                var empty = _devicesList.Items.Count == 0;
                _devicesList.Visible = !empty;
                _devicesEmpty.Visible = empty;
                if (empty)
                {
                    if (_devicesStatus.ForeColor != DangerColor)
                    {
                        _devicesEmpty.Text = "Компьютеры не найдены.\r\nНажмите «Обновить список», чтобы повторить поиск.";
                    }

                    _devicesEmpty.BringToFront();
                }
                else
                {
                    _devicesList.BringToFront();
                    LayoutDeviceColumns();
                }
            }
        }
    }

    private void RenderDevices(IReadOnlyList<DiscoveredComputer> computers)
    {
        _devicesList.BeginUpdate();
        try
        {
            _devicesList.Items.Clear();

            foreach (var computer in computers)
            {
                var row = new ListViewItem(string.IsNullOrWhiteSpace(computer.Name) ? "Без имени" : computer.Name)
                {
                    Tag = computer,
                    BackColor = Color.White,
                    ForeColor = PrimaryText,
                    ToolTipText =
                        $"Компьютер: {(string.IsNullOrWhiteSpace(computer.Name) ? "имя не определено" : computer.Name)}" +
                        $"{Environment.NewLine}IP-адрес: {computer.Ip}" +
                        $"{Environment.NewLine}Ping: {(computer.Ping ? "отвечает" : "нет ответа")}" +
                        $"{Environment.NewLine}SMB (порт 445): {(computer.Smb ? "доступен" : "недоступен")}" +
                        $"{(string.IsNullOrWhiteSpace(computer.Adapter) ? string.Empty : $"{Environment.NewLine}Сеть: {computer.Adapter}")}",
                };
                row.UseItemStyleForSubItems = false;

                var ipItem = row.SubItems.Add(computer.Ip);
                ipItem.ForeColor = PrimaryText;
                ipItem.BackColor = Color.White;

                var smbItem = row.SubItems.Add(computer.Smb ? "доступен" : "недоступен");
                smbItem.ForeColor = computer.Smb ? SuccessColor : DangerColor;
                smbItem.BackColor = Color.White;

                var adapterItem = row.SubItems.Add(string.IsNullOrWhiteSpace(computer.Adapter) ? "—" : computer.Adapter);
                adapterItem.ForeColor = MutedText;
                adapterItem.BackColor = Color.White;

                _devicesList.Items.Add(row);
            }
        }
        finally
        {
            _devicesList.EndUpdate();
        }

        var empty = _devicesList.Items.Count == 0;
        _devicesList.Visible = !empty;
        _devicesEmpty.Visible = empty;
        if (!empty)
        {
            _devicesList.BringToFront();
            LayoutDeviceColumns();
        }
    }

    private void AttachDropTarget(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += DragEnterHandler;
        control.DragDrop += DragDropHandler;
    }

    private void DragEnterHandler(object? sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void DragDropHandler(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            AddPaths(paths);
        }
    }

    private enum ButtonKind
    {
        Secondary,
        Primary,
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var r = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2);
        if (r <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var d = r * 2;
        var arc = new Rectangle(bounds.Location, new Size(d, d));
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - d;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - d;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed class CardPanel : Panel
    {
        public CardPanel()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = PageBack;
            Padding = new Padding(18, 14, 18, 14);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width > 0 && rect.Height > 0)
            {
                using var path = CreateRoundedRect(rect, 18);
                using var fill = new SolidBrush(CardFill);
                e.Graphics.FillPath(fill, path);
                using var border = new Pen(BorderColor, 1f);
                e.Graphics.DrawPath(border, path);
            }

            base.OnPaint(e);
        }
    }

    private sealed class RoundedButton : Button
    {
        private bool _hovered;
        private bool _pressed;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color FillColor { get; set; } = Color.White;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color HoverColor { get; set; } = Color.FromArgb(246, 248, 255);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color PressedColor { get; set; } = Color.FromArgb(238, 242, 255);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color OutlineColor { get; set; } = Color.FromArgb(203, 213, 225);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Color TextColor { get; set; } = Color.FromArgb(15, 23, 42);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowOutline { get; set; } = true;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int CornerRadius { get; set; } = 10;

        public RoundedButton()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.White;
            Cursor = Cursors.Hand;
            UseMnemonic = false;
            TabStop = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            // Закрашиваем фон до отрисовки скруглённой кнопки, чтобы в углах не оставалось чёрных пикселей.
            graphics.Clear(BackColor);

            var fill = FillColor;
            var outline = OutlineColor;
            var text = TextColor;

            if (!Enabled)
            {
                fill = Color.FromArgb(248, 250, 252);
                outline = Color.FromArgb(226, 232, 240);
                text = Color.FromArgb(148, 163, 184);
            }
            else if (_pressed)
            {
                fill = PressedColor;
            }
            else if (_hovered)
            {
                fill = HoverColor;
            }

            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                using var path = CreateRoundedRect(bounds, CornerRadius);
                using var fillBrush = new SolidBrush(fill);
                graphics.FillPath(fillBrush, path);
                if (ShowOutline)
                {
                    using var outlinePen = new Pen(outline, 1f);
                    graphics.DrawPath(outlinePen, path);
                }
            }

            TextRenderer.DrawText(
                graphics,
                Text,
                Font,
                ClientRectangle,
                text,
                TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine);

            if (Focused && ShowFocusCues)
            {
                var focusRect = Rectangle.Inflate(ClientRectangle, -4, -4);
                ControlPaint.DrawFocusRectangle(graphics, focusRect, text, fill);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            _pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }

            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            _pressed = false;
            Invalidate();
            base.OnMouseUp(mevent);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }
    }
}
