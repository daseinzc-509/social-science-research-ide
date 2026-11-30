using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SRA.Desktop.Models;
using SRA.Desktop.Services;

namespace SRA.Desktop.Views;

/// <summary>
/// 统一模型配置中心：管理 Lite / Pro / Vision 三阶段连接、网络代理以及 Docling 独立引擎、离线模型与增强开关。
/// 所有配置直接写入 SRA 后端统一加密存储，不生成桌面端独立凭据缓存。
/// </summary>
public sealed class ModelCenterWindow : Window
{
    private sealed record ProviderPreset(string Label, string DefaultName, string BaseUrl, string ModelHint);

    private static readonly ProviderPreset[] ProviderPresets =
    [
        new("火山方舟 Ark", "火山方舟 Ark", "https://ark.cn-beijing.volces.com/api/v3", "如：doubao-seed-1-6-250615 或 ep-..."),
        new("火山方舟 Plan", "火山方舟 Plan", "https://ark.cn-beijing.volces.com/api/plan/v3", "如：doubao-seed-2.1-lite / kimi-k2"),
        new("DeepSeek", "DeepSeek", "https://api.deepseek.com/v1", "如：deepseek-chat / deepseek-reasoner"),
        new("阿里云百炼", "阿里云百炼", "https://dashscope.aliyuncs.com/compatible-mode/v1", "如：qwen-plus / qwen-max"),
        new("硅基流动", "硅基流动", "https://api.siliconflow.cn/v1", "如：Qwen/Qwen2.5-72B-Instruct"),
        new("OpenAI", "OpenAI", "https://api.openai.com/v1", "如：gpt-4.1-mini / gpt-4.1"),
        new("本地 Ollama", "本地 Ollama", "http://127.0.0.1:11434/v1", "如：qwen2.5:14b（本地无需 API Key）"),
    ];

    private static readonly string[] EngineStepNames =
    [
        "1. 创建虚拟环境",
        "2. PyTorch CPU",
        "3. Docling + OCR",
        "4. 引擎自检",
    ];

    private static readonly Regex StepTagRegex = new(@"\[(\d+)/(\d+)\]", RegexOptions.Compiled);

    private readonly SraApiClient _api;
    private readonly Dictionary<(AvaloniaObject Target, AvaloniaProperty Property), IDisposable> _resourceBindings = new();

    // 网络代理控件
    private readonly ComboBox _downloadMode = Picker("系统代理", "直连", "自定义 HTTP 代理");
    private readonly ComboBox _aiMode = Picker("系统代理", "直连", "自定义 HTTP 代理");
    private readonly TextBox _downloadProxy = Edit("http://127.0.0.1:7890");
    private readonly TextBox _aiProxy = Edit("http://127.0.0.1:7890");

    // Docling 引擎与离线模型控件
    private readonly TextBlock _engineState = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12.5,
        LineHeight = 20,
    };
    private readonly ComboBox _engineMirror = Picker(
        "官方源（PyPI + PyTorch CPU）",
        "清华大学 PyPI 镜像（推荐国内）",
        "阿里云 PyPI 镜像（推荐国内）");
    private readonly TextBox _customPypiIndex = Edit("可选自定义 HTTPS PyPI 源（留空则使用上方预设）");
    private readonly Button _installEngineButton;
    private readonly Button _verifyEngineButton;
    private readonly Button _uninstallEngineButton;
    private readonly Button _downloadModelsButton;
    private readonly Button _verifyModelsButton;
    private readonly TextBlock _modelDependencyHint;
    private readonly TextBlock _modelState = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12.5,
        LineHeight = 20,
    };
    private readonly CheckBox _includeFormula = new() { Content = "下载时包含公式模型权重" };
    private readonly CheckBox _useManagedModels = new() { Content = "使用已离线验证的托管 Docling 模型" };
    private readonly CheckBox _formulaEnabled = new() { Content = "启用本地公式识别（不调用付费 AI）" };
    private readonly CheckBox _visionEnabled = new() { Content = "允许按需分析单张图片（调用 Vision API 可能计费）" };

    // Docling 内嵌可视化进度面板（按任务类型就地挂载到步骤 1 或步骤 2 卡片内，空闲隐藏）
    private readonly Border _doclingJobPanel;
    private readonly ContentControl _engineJobHost = new() { IsVisible = false };
    private readonly ContentControl _modelJobHost = new() { IsVisible = false };
    private readonly TabControl _tabs;
    private readonly Border _footer;
    private readonly TextBlock _jobTitleText = new()
    {
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock _jobPercentText = new()
    {
        FontSize = 12,
        FontWeight = FontWeight.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _jobBadgeText = new()
    {
        FontSize = 11.5,
        FontWeight = FontWeight.SemiBold,
    };
    private readonly Border _jobBadgeBorder;
    private readonly ProgressBar _jobProgressBar = new()
    {
        Minimum = 0,
        Maximum = 100,
        Value = 0,
        Height = 8,
        CornerRadius = new CornerRadius(4),
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly WrapPanel _stepPillsPanel = new()
    {
        ItemSpacing = 8,
        LineSpacing = 6,
    };
    private readonly Border[] _stepPillBorders = new Border[EngineStepNames.Length];
    private readonly TextBlock[] _stepPillLabels = new TextBlock[EngineStepNames.Length];
    private readonly TextBox _jobLogBox = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 110,
        MaxHeight = 168,
        FontSize = 11.5,
        IsUndoEnabled = false,
        Classes = { "readonly-code" },
    };
    private readonly Button _cancelJobButton;
    private readonly Button _dismissJobPanelButton;
    private readonly DispatcherTimer _elapsedTimer;

    // AI 服务商控件
    private readonly TextBlock _effectiveConnections = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12.5,
        LineHeight = 22,
    };
    private readonly ComboBox _profiles = new()
    {
        MinWidth = 260,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        PlaceholderText = "尚无已保存配置，可在下方填写后保存",
    };
    private readonly ComboBox _stage = Picker(
        "Lite + Pro（同时应用）",
        "Lite · 事实索引",
        "Pro · 深度审读",
        "Vision · 图片分析");
    private readonly Button _discoverModelsButton;
    private readonly StackPanel _remoteModelsContainer;
    private readonly TextBlock _remoteModelsHint = new()
    {
        FontSize = 11.5,
        Classes = { "muted" },
    };
    private readonly ComboBox _remoteModels = new()
    {
        MinWidth = 260,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        PlaceholderText = "请选择从服务商读取到的可用 Model ID…",
        IsVisible = false,
    };
    private readonly TextBox _name = Edit("如：火山方舟 Plan");
    private readonly TextBox _url = Edit("如：https://ark.cn-beijing.volces.com/api/v3");
    private readonly TextBox _model = Edit("如：doubao-seed-2.1-lite（可先点右侧读取列表）");
    private readonly TextBox _key = Edit("请输入 API Key（加密保存，不会回显）");
    private readonly TextBox _tokens = Edit("8192");
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        LineHeight = 19,
    };

    private List<ProfileEntry> _profileEntries = new();
    private bool _loading;
    private bool _engineReady;
    private bool _engineCanVerify;
    private bool _engineCanUninstall;
    private string? _activeDoclingJobId;
    private DateTimeOffset? _activeJobStartedAt;
    private CancellationTokenSource? _jobWatchCts;

    private sealed class ProfileEntry
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public int MaxTokens { get; init; } = 8192;
        public bool HasApiKey { get; init; }
        public override string ToString() => $"{Name} · {Model}";
    }

    private static ComboBox Picker(params string[] choices) => new()
    {
        ItemsSource = choices,
        SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    private static TextBox Edit(string placeholder) => new()
    {
        PlaceholderText = placeholder,
        MinWidth = 200,
    };

    private static Button Action(string text, Action callback, string styleClass = "secondary", string? extraClass = null)
    {
        var button = new Button { Content = text };
        button.Classes.Add(styleClass);
        if (!string.IsNullOrEmpty(extraClass)) button.Classes.Add(extraClass);
        button.Click += (_, _) => callback();
        return button;
    }

    private static TextBlock FieldLabel(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = FontWeight.SemiBold,
        Classes = { "muted" },
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 11.5,
        LineHeight = 18,
        Classes = { "muted" },
    };

    private static Border Card(string styleClass, string title, string? description, params Control[] children)
    {
        var stack = new StackPanel { Spacing = 11 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15.5,
            FontWeight = FontWeight.SemiBold,
        });
        if (!string.IsNullOrWhiteSpace(description))
        {
            stack.Children.Add(Hint(description));
        }
        foreach (var child in children) stack.Children.Add(child);
        var border = new Border
        {
            Padding = new Thickness(20, 18),
            Child = stack,
        };
        border.Classes.Add(styleClass);
        return border;
    }

    private static StackPanel FieldGroup(string label, Control input) => new()
    {
        Spacing = 5,
        Children = { FieldLabel(label), input },
    };

    private static WrapPanel Buttons(params Control[] children)
    {
        var panel = new WrapPanel { ItemSpacing = 9, LineSpacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static ScrollViewer TabPage(params Control[] cards)
    {
        var content = new StackPanel
        {
            Spacing = 14,
            Margin = new Thickness(4, 14, 12, 22),
        };
        foreach (var card in cards) content.Children.Add(card);
        return new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private void BindDynamicBrush(AvaloniaObject target, AvaloniaProperty property, string resourceKey)
    {
        var key = (target, property);
        if (_resourceBindings.TryGetValue(key, out var existing))
        {
            existing.Dispose();
        }
        _resourceBindings[key] = target.Bind(property, this.GetResourceObservable(resourceKey));
    }

    private Border CreateDivider()
    {
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 4, 0, 2),
        };
        BindDynamicBrush(divider, Border.BackgroundProperty, "OutlineSubtleBrush");
        return divider;
    }

    public ModelCenterWindow(SraApiClient api, int initialTabIndex = 0)
    {
        _api = api;
        Title = "SRA · 模型配置中心";
        Width = 960;
        Height = 840;
        MinWidth = 740;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _key.PasswordChar = '●';
        _profiles.SelectionChanged += (_, _) => ShowSelectedProfile();
        _remoteModels.SelectionChanged += (_, _) =>
        {
            if (_remoteModels.SelectedItem is string modelId && !string.IsNullOrWhiteSpace(modelId))
            {
                _model.Text = modelId;
                _status.Text = $"已选择模型：{modelId}。确认无误后点击下方「保存并应用到选定阶段」。";
            }
        };

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _elapsedTimer.Tick += (_, _) => UpdateElapsedBadge();

        // Tab 1: AI 服务商（顶部实际生效模型 + 一体化服务商配置与应用卡片）
        var effectiveCard = Card(
            "tonal-card",
            "当前实际生效的模型",
            "展示分析器当前实际使用的 Lite、Pro、Vision 连接，而非仅显示配置名称。旧设置仍然有效，可一键导入。",
            _effectiveConnections);

        // 常见服务商快捷预设条
        var presetPanel = new WrapPanel { ItemSpacing = 7, LineSpacing = 7 };
        foreach (var preset in ProviderPresets)
        {
            var captured = preset;
            var chip = Action(captured.Label, () => ApplyProviderPreset(captured), "secondary", "compact");
            ToolTip.SetTip(chip, $"填入 {captured.BaseUrl}");
            presetPanel.Children.Add(chip);
        }
        var presetSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                FieldLabel("快速填入常见服务商（不会覆盖已有 API Key）"),
                presetPanel,
            },
        };

        var nameTokenRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,*"),
            ColumnSpacing = 12,
        };
        var nameField = FieldGroup("配置名称", _name);
        var tokensField = FieldGroup("单次最大输出 Token（Lite/Pro）", _tokens);
        Grid.SetColumn(nameField, 0);
        Grid.SetColumn(tokensField, 1);
        nameTokenRow.Children.Add(nameField);
        nameTokenRow.Children.Add(tokensField);

        // Model ID 与「从服务商读取模型列表」按钮同行排列
        _discoverModelsButton = Action(
            "从服务商读取模型列表",
            () => _ = RunAsync(DiscoverRemoteModelsAsync),
            "tonal");
        _discoverModelsButton.VerticalAlignment = VerticalAlignment.Stretch;
        var modelRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
        };
        Grid.SetColumn(_model, 0);
        Grid.SetColumn(_discoverModelsButton, 1);
        modelRow.Children.Add(_model);
        modelRow.Children.Add(_discoverModelsButton);

        // 候选模型列表容器：默认完全隐藏，仅在成功读取到模型后展开
        _remoteModelsContainer = new StackPanel
        {
            Spacing = 5,
            IsVisible = false,
            Children = { _remoteModelsHint, _remoteModels },
        };

        var applyActionBox = new Border
        {
            Padding = new Thickness(14, 12),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    FieldGroup("应用到哪个分析阶段？（首次使用推荐选择「Lite + Pro」）", _stage),
                    Hint("“保存并应用”会立即更新下一次分析的真实连接，已运行中的分析不受影响；Vision 仍需在图片分析时明确确认外发。"),
                    Buttons(
                        Action("保存并应用到选定阶段", () => _ = RunAsync(SaveAndActivateAsync), "primary"),
                        Action("测试连接（可能计费）", () => _ = RunAsync(TestProfileAsync), "tonal"),
                        Action("仅保存到配置列表", () => _ = RunAsync(SaveProfileAsync), "secondary")),
                },
            },
        };
        applyActionBox.Classes.Add("soft-card");

        var profileEditorCard = Card(
            "card",
            "API 服务商与模型配置",
            "按顺序填写 Base URL 与 API Key 后，即可直接免保存点击「从服务商读取模型列表」选模型，再一键保存并应用。",
            FieldGroup("已保存的 API 服务商 / 模型配置", _profiles),
            Buttons(
                Action("新建配置", ClearEditor, "secondary", "compact"),
                Action("导入原有 Lite / Pro / Vision", () => _ = RunAsync(ImportExistingAsync), "tonal", "compact"),
                Action("删除选中", () => _ = RunAsync(DeleteProfileAsync), "danger", "compact")),
            CreateDivider(),
            presetSection,
            nameTokenRow,
            FieldGroup("Base URL", _url),
            FieldGroup("API Key（加密保存，不会回显）", _key),
            FieldGroup("Model ID（以服务商实际 ID 为准）", modelRow),
            _remoteModelsContainer,
            CreateDivider(),
            applyActionBox);

        // Tab 2: 网络代理
        var downloadProxyCard = Card(
            "card",
            "Docling / Hugging Face 下载代理",
            "仅用于本地 Docling 引擎安装与模型权重下载。自定义代理填写 HTTP/Mixed 端口，不要填 SOCKS-only 端口。",
            FieldGroup("下载代理模式", _downloadMode),
            FieldGroup("自定义代理地址", _downloadProxy));

        var aiProxyCard = Card(
            "card",
            "AI API 请求代理",
            "与模型下载代理完全独立；使用国内 API 服务商时可单独设为直连。",
            FieldGroup("AI API 代理模式", _aiMode),
            FieldGroup("自定义代理地址", _aiProxy),
            Buttons(Action("保存网络设置", () => _ = RunAsync(SaveNetworkAsync), "primary")));

        // Tab 3: Docling / 增强
        var engineStateBox = new Border
        {
            Padding = new Thickness(14, 12),
            Child = _engineState,
        };
        engineStateBox.Classes.Add("tonal-card");

        _installEngineButton = Action("一键安装 / 更新 Docling 引擎（CPU 版）", () => _ = RunAsync(InstallDoclingEngineAsync), "primary");
        _verifyEngineButton = Action("验证本地引擎", () => _ = RunAsync(VerifyDoclingEngineAsync), "tonal");
        _uninstallEngineButton = Action("清理独立引擎", () => _ = RunAsync(UninstallDoclingEngineAsync), "danger", "compact");
        _uninstallEngineButton.IsEnabled = false;

        // 构建 4 步胶囊进度条
        for (var i = 0; i < EngineStepNames.Length; i++)
        {
            var label = new TextBlock
            {
                Text = EngineStepNames[i],
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
            };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 4),
                Child = label,
            };
            _stepPillLabels[i] = label;
            _stepPillBorders[i] = pill;
            _stepPillsPanel.Children.Add(pill);
        }
        SetStepPills(currentStep: 0, allDone: false, failed: false);

        _jobBadgeBorder = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _jobBadgeText,
        };
        _cancelJobButton = Action("取消当前任务", () => _ = RunAsync(CancelActiveDoclingJobAsync), "danger", "compact");
        _dismissJobPanelButton = Action("收起日志", DismissJobPanel, "ghost", "compact");
        _dismissJobPanelButton.IsVisible = false;

        var jobHeaderRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(_jobTitleText, 0);
        Grid.SetColumn(_jobBadgeBorder, 1);
        Grid.SetColumn(_cancelJobButton, 2);
        Grid.SetColumn(_dismissJobPanelButton, 3);
        jobHeaderRow.Children.Add(_jobTitleText);
        jobHeaderRow.Children.Add(_jobBadgeBorder);
        jobHeaderRow.Children.Add(_cancelJobButton);
        jobHeaderRow.Children.Add(_dismissJobPanelButton);

        var progressBarRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
        };
        Grid.SetColumn(_jobProgressBar, 0);
        Grid.SetColumn(_jobPercentText, 1);
        progressBarRow.Children.Add(_jobProgressBar);
        progressBarRow.Children.Add(_jobPercentText);

        _doclingJobPanel = new Border
        {
            Padding = new Thickness(14, 12),
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 9,
                Children =
                {
                    jobHeaderRow,
                    progressBarRow,
                    _stepPillsPanel,
                    new TextBlock
                    {
                        Text = "实时安装 / 下载日志（关闭窗口不会中断后台下载，重新打开会自动续接）",
                        FontSize = 11,
                        Classes = { "muted" },
                    },
                    _jobLogBox,
                },
            },
        };
        _doclingJobPanel.Classes.Add("soft-card");

        var engineCard = Card(
            "card",
            "步骤 1 · 本地 PDF 解析引擎（CPU-only Docling）",
            "必需组件：瘦壳精简安装包按需安装独立的 CPU-only Docling 运行时（首次约需下载 300–500 MB）。国内网络建议选「清华大学」或「阿里云」镜像；自动复用「网络代理」页的下载代理，绝不传递任何 AI API Key。",
            engineStateBox,
            FieldGroup("下载镜像源", _engineMirror),
            FieldGroup("自定义 PyPI 源（可选，仅支持 HTTPS）", _customPypiIndex),
            Buttons(
                _installEngineButton,
                _verifyEngineButton,
                _uninstallEngineButton,
                Action("刷新状态", () => _ = RunAsync(LoadAsync), "ghost")),
            _engineJobHost);

        var doclingStateBox = new Border
        {
            Padding = new Thickness(14, 12),
            Child = _modelState,
        };
        doclingStateBox.Classes.Add("tonal-card");

        _modelDependencyHint = Hint("请先完成上方「步骤 1 · 本地 PDF 解析引擎」安装并验证通过后，再下载或验证离线权重。");
        _modelDependencyHint.IsVisible = false;
        _downloadModelsButton = Action("下载并验证", () => _ = RunAsync(() => StartModelOperationAsync(true)), "primary");
        _verifyModelsButton = Action("验证已有模型", () => _ = RunAsync(() => StartModelOperationAsync(false)), "tonal");

        var doclingCard = Card(
            "card",
            "步骤 2 · Docling 离线解析权重（可选预下载）",
            "可选组件：提前下载布局/表格/RapidOCR 权重并在独立离线进程中完成 PDF/OCR 转换校验，验证通过后可彻底离线解析；未预下载时首次导入 PDF 也会按需拉取。",
            doclingStateBox,
            _modelDependencyHint,
            _includeFormula,
            _useManagedModels,
            Buttons(
                _downloadModelsButton,
                _verifyModelsButton,
                Action("保存本地模型使用模式", () => _ = RunAsync(SetModelModeAsync), "secondary"),
                Action("刷新状态", () => _ = RunAsync(LoadAsync), "ghost")),
            _modelJobHost);

        var enhancementsCard = Card(
            "card",
            "本地公式与图片分析开关",
            "公式开关在新解析任务中生效；Vision 模型和密钥统一在“AI 服务商”页指定，这里只控制是否允许按需使用。",
            _formulaEnabled,
            Hint("如果需要额外公式权重，请先在上方勾选下载选项并完成离线验证。"),
            _visionEnabled,
            Hint("开启后不会自动外发图片，也不会覆盖已经选择的 Vision 配置；每张图片分析均需研究者明确确认。"),
            Buttons(Action("保存公式 / 图片开关", () => _ = RunAsync(SaveEnhancementsAsync), "primary")));

        var header = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock
        {
            Text = "MODEL CENTER",
            Classes = { "eyebrow" },
        });
        header.Children.Add(new TextBlock
        {
            Text = "统一模型配置中心",
            Classes = { "h1" },
        });
        header.Children.Add(Hint("一个入口管理三类 AI 任务、网络代理与 Docling；配置同步到 SRA 原有加密存储，不生成第二份生效设置。"));

        _tabs = new TabControl
        {
            Classes = { "paper-tabs" },
            ItemsSource = new[]
            {
                new TabItem { Header = "AI 服务商", Content = TabPage(effectiveCard, profileEditorCard) },
                new TabItem { Header = "网络代理", Content = TabPage(downloadProxyCard, aiProxyCard) },
                new TabItem { Header = "Docling / 增强", Content = TabPage(engineCard, doclingCard, enhancementsCard) },
            },
            SelectedIndex = Math.Clamp(initialTabIndex, 0, 2),
        };
        _tabs.SelectionChanged += (_, _) => UpdateFooterVisibility();

        var tabsSurface = new Border
        {
            Padding = new Thickness(12, 4, 8, 8),
            ClipToBounds = true,
            Child = _tabs,
        };
        tabsSurface.Classes.Add("workspace-surface");

        _status.Text = "正在加载配置…";
        _footer = new Border
        {
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(16, 11),
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock { Text = "运行状态", FontSize = 11.5, FontWeight = FontWeight.SemiBold, Classes = { "muted" } },
                    _status,
                },
            },
        };
        _footer.Classes.Add("soft-card");

        var shell = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24, 20, 24, 20) };
        Grid.SetRow(header, 0);
        Grid.SetRow(tabsSurface, 1);
        Grid.SetRow(_footer, 2);
        shell.Children.Add(header);
        shell.Children.Add(tabsSurface);
        shell.Children.Add(_footer);
        Content = shell;

        Opened += async (_, _) => await RunAsync(LoadAsync);
        Closed += (_, _) => CleanupOnClose();
    }

    private void CleanupOnClose()
    {
        _elapsedTimer.Stop();
        // 关闭窗口只停止前端监听，不终止后端正在执行的安装/下载任务
        _jobWatchCts?.Cancel();
        _jobWatchCts?.Dispose();
        _jobWatchCts = null;
        foreach (var binding in _resourceBindings.Values)
        {
            binding.Dispose();
        }
        _resourceBindings.Clear();
    }

    private static string Value(JsonElement element, string name, string fallback = "")
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property))
            return fallback;
        return property.ValueKind == JsonValueKind.String ? property.GetString() ?? fallback : fallback;
    }

    private static int Choice(string mode) => mode switch { "direct" => 1, "custom" => 2, _ => 0 };
    private static string SelectedMode(ComboBox combo) => combo.SelectedIndex switch { 1 => "direct", 2 => "custom", _ => "system" };
    private static int MirrorChoice(string preset) => preset switch { "tsinghua" => 1, "aliyun" => 2, _ => 0 };
    private string SelectedMirrorPreset() => _engineMirror.SelectedIndex switch { 1 => "tsinghua", 2 => "aliyun", _ => "default" };
    private string SelectedStage() => _stage.SelectedIndex switch
    {
        0 => "lite+pro",
        1 => "lite",
        2 => "pro",
        3 => "vision",
        _ => "lite+pro",
    };

    private async Task RunAsync(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException)
        {
            // 窗口关闭时取消监听，静默忽略
        }
        catch (SraJobCancelledException)
        {
            _status.Text = "后台任务已取消。";
        }
        catch (Exception ex) { _status.Text = "操作失败：" + ex.Message; }
    }

    private void ApplyProviderPreset(ProviderPreset preset)
    {
        var currentName = _name.Text?.Trim() ?? "";
        var isDefaultName = string.IsNullOrEmpty(currentName)
            || ProviderPresets.Any(p => string.Equals(p.DefaultName, currentName, StringComparison.OrdinalIgnoreCase));
        if (isDefaultName)
        {
            _name.Text = preset.DefaultName;
        }
        _url.Text = preset.BaseUrl;
        _model.PlaceholderText = preset.ModelHint;
        ResetRemoteModels();
        _status.Text = $"已填入「{preset.Label}」预设地址。请填写 API Key 后点击「从服务商读取模型列表」或手动输入 Model ID。";
    }

    private void ResetRemoteModels()
    {
        _remoteModels.SelectedItem = null;
        _remoteModels.ItemsSource = null;
        _remoteModels.IsVisible = false;
        _remoteModelsContainer.IsVisible = false;
    }

    private static string StageDescription(JsonElement stages, string slot, string label)
    {
        if (!stages.TryGetProperty(slot, out var current)) return label + "：状态未知";
        var model = Value(current, "model");
        var origin = Value(current, "origin");
        var source = origin switch
        {
            "profile" => "命名配置 · " + Value(current, "profile_name"),
            "legacy" => "现有设置（可导入）",
            _ => "尚未配置",
        };
        var enabled = current.TryGetProperty("enabled", out var enabledFlag) && enabledFlag.GetBoolean();
        var extra = slot == "vision" && !enabled ? " · 使用开关关闭" : "";
        var url = Value(current, "base_url");
        var host = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? " · " + parsed.Host : "";
        return $"{label}：{(string.IsNullOrEmpty(model) ? "未选择" : model)}  |  {source}{host}{extra}";
    }

    private void UpdateDoclingActionButtons()
    {
        var busy = !string.IsNullOrEmpty(_activeDoclingJobId);
        _installEngineButton.IsEnabled = !busy;
        _verifyEngineButton.IsEnabled = !busy && _engineCanVerify;
        _uninstallEngineButton.IsEnabled = !busy && _engineCanUninstall;
        _downloadModelsButton.IsEnabled = !busy && _engineReady;
        _verifyModelsButton.IsEnabled = !busy && _engineReady;
        _modelDependencyHint.IsVisible = !_engineReady;
    }

    private async Task LoadAsync()
    {
        var root = await _api.GetModelCenterAsync();
        var network = root.GetProperty("network");
        _downloadMode.SelectedIndex = Choice(Value(network, "download_mode"));
        _downloadProxy.Text = Value(network, "download_proxy");
        _aiMode.SelectedIndex = Choice(Value(network, "ai_mode"));
        _aiProxy.Text = Value(network, "ai_proxy");

        var models = root.GetProperty("models");
        var enabled = models.GetProperty("managed_enabled").GetBoolean();
        var verified = models.GetProperty("verified").GetBoolean();
        _useManagedModels.IsChecked = enabled;
        _modelState.Text = $"托管模式：{(enabled ? "已启用" : "关闭（兼容旧模型缓存）")} · "
            + $"{(verified ? "已通过离线验证" : "尚未通过离线验证")}\n"
            + "模型路径：" + Value(models, "model_directory") + "\n"
            + "Docling 版本：" + Value(models, "docling_version");

        if (root.TryGetProperty("engine", out var engine) && engine.ValueKind == JsonValueKind.Object)
        {
            var mode = Value(engine, "mode", "missing");
            var ver = Value(engine, "docling_version", "missing");
            var torchVer = Value(engine, "torch_version");
            _engineReady = engine.TryGetProperty("ready", out var readyEl) && readyEl.GetBoolean();
            var managedAvailable = engine.TryGetProperty("managed_available", out var ma) && ma.GetBoolean();
            var pythonExists = engine.TryGetProperty("managed_python_exists", out var pyEl) && pyEl.GetBoolean();
            var dirExists = engine.TryGetProperty("managed_dir_exists", out var dirEl) && dirEl.GetBoolean();
            // 即使上次安装中途失败/未自检，只要已生成独立虚拟环境或目录，就允许直接重验或清理
            _engineCanVerify = managedAvailable || pythonExists;
            _engineCanUninstall = managedAvailable || dirExists;
            var uvAvailable = engine.TryGetProperty("uv_available", out var uv) && uv.GetBoolean();
            var modeSummary = mode switch
            {
                "embedded" => $"内置引擎已就绪 · docling {ver}（当前运行环境已包含 Docling）",
                "managed" => $"独立托管引擎已就绪 · docling {ver}" + (string.IsNullOrWhiteSpace(torchVer) ? "" : $" · torch {torchVer}"),
                _ when pythonExists => "检测到未完成自检的本地 Docling 引擎（可点击「一键安装」重试或「清理独立引擎」）",
                _ => "未安装本地 Docling 引擎（导入 PDF 前请点击下方“一键安装”）",
            };
            _engineState.Text = modeSummary
                + "\n引擎目录：" + Value(engine, "engine_dir", "—")
                + "\n安装器工具：" + (uvAvailable ? "已检测到 uv（快速独立安装）" : "未检测到 uv（开发态将回退至 venv + pip）");
            _engineMirror.SelectedIndex = MirrorChoice(Value(engine, "mirror_preset", "default"));
            _customPypiIndex.Text = Value(engine, "custom_pypi_index");
        }
        else
        {
            _engineReady = false;
            _engineCanVerify = false;
            _engineCanUninstall = false;
            _engineState.Text = "当前后端未返回本地引擎信息，请确认 Python 后端为最新版本。";
        }
        UpdateDoclingActionButtons();

        if (root.TryGetProperty("enhancements", out var prefs))
        {
            _formulaEnabled.IsChecked = prefs.GetProperty("formula_enabled").GetBoolean();
            _visionEnabled.IsChecked = prefs.GetProperty("vision_enabled").GetBoolean();
            _includeFormula.IsChecked = _formulaEnabled.IsChecked;
        }
        if (root.TryGetProperty("effective", out var effective))
        {
            _effectiveConnections.Text = string.Join("\n", new[]
            {
                StageDescription(effective, "lite", "Lite"),
                StageDescription(effective, "pro", "Pro"),
                StageDescription(effective, "vision", "Vision"),
            });
        }
        else
        {
            _effectiveConnections.Text = "当前模型信息暂不可用，请检查 Python 后端版本。";
        }

        var profiles = root.GetProperty("profiles");
        var selectedId = (_profiles.SelectedItem as ProfileEntry)?.Id;
        _profileEntries = profiles.GetProperty("profiles").EnumerateArray().Select(p => new ProfileEntry
        {
            Id = Value(p, "id"), Name = Value(p, "name"), BaseUrl = Value(p, "base_url"),
            Model = Value(p, "model"),
            MaxTokens = p.TryGetProperty("max_tokens", out var limit) ? limit.GetInt32() : 8192,
            HasApiKey = p.TryGetProperty("has_api_key", out var has) && has.GetBoolean(),
        }).ToList();
        _loading = true;
        _profiles.ItemsSource = _profileEntries;
        _profiles.SelectedItem = _profileEntries.FirstOrDefault(p => p.Id == selectedId) ?? _profileEntries.FirstOrDefault();
        _loading = false;
        if (_profiles.SelectedItem is ProfileEntry) ShowSelectedProfile();
        else ClearEditor(updateStatus: false);

        if (string.IsNullOrEmpty(_activeDoclingJobId))
        {
            _status.Text = "配置已同步。填写 Base URL 与 API Key 后可直接读取模型列表，点击「保存并应用到选定阶段」立即生效。";
        }

        await TryReattachActiveDoclingJobAsync();
    }

    private static bool IsDoclingJobKind(string? kind) => kind is
        "docling-engine-install" or
        "docling-engine-verify" or
        "docling-model-download" or
        "docling-model-verify";

    private async Task TryReattachActiveDoclingJobAsync()
    {
        if (!string.IsNullOrEmpty(_activeDoclingJobId))
        {
            return;
        }
        try
        {
            var jobs = await _api.ListJobsAsync(20);
            var active = jobs.FirstOrDefault(j =>
                IsDoclingJobKind(j.Kind) && (j.Status is "queued" or "running"));
            if (active is null)
            {
                return;
            }
            // 在后台无阻塞续接该活跃任务，避免阻塞 LoadAsync 结束
            _ = RunAsync(() => WatchDoclingJobAsync(active.Id, active.Kind, active));
        }
        catch
        {
            // 查询任务列表失败不阻断常规模型中心加载
        }
    }

    private void ShowSelectedProfile()
    {
        if (_loading || _profiles.SelectedItem is not ProfileEntry p) return;
        _name.Text = p.Name;
        _url.Text = p.BaseUrl;
        _model.Text = p.Model;
        _tokens.Text = p.MaxTokens.ToString(CultureInfo.InvariantCulture);
        _key.Text = "";
        ResetRemoteModels();
        _key.PlaceholderText = p.HasApiKey ? "密钥已安全保存，留空不更改" : "请输入 API Key";
    }

    private void ClearEditor() => ClearEditor(updateStatus: true);

    private void ClearEditor(bool updateStatus)
    {
        _profiles.SelectedItem = null;
        _name.Text = "";
        _url.Text = "";
        _model.Text = "";
        _key.Text = "";
        _tokens.Text = "8192";
        ResetRemoteModels();
        _key.PlaceholderText = "请输入 API Key（加密保存，不会回显）";
        if (updateStatus)
        {
            _status.Text = "新建配置：可先点击上方常见服务商预设，填写 API Key 后直接读取模型列表。";
        }
    }

    private void SelectProfile(string id)
    {
        _profiles.SelectedItem = _profileEntries.FirstOrDefault(p => p.Id == id);
    }

    private bool HasUnsavedChangesFor(ProfileEntry profile)
    {
        var nameChanged = !string.Equals(_name.Text?.Trim() ?? "", profile.Name, StringComparison.Ordinal);
        var urlChanged = !string.Equals((_url.Text?.Trim() ?? "").TrimEnd('/'), profile.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var modelChanged = !string.Equals(_model.Text?.Trim() ?? "", profile.Model, StringComparison.Ordinal);
        var keyEntered = !string.IsNullOrWhiteSpace(_key.Text);
        var tokensChanged = !int.TryParse(_tokens.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) || tokens != profile.MaxTokens;
        return nameChanged || urlChanged || modelChanged || keyEntered || tokensChanged;
    }

    private async Task<string> SaveProfileCoreAsync()
    {
        if (!int.TryParse(_tokens.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens))
            throw new InvalidOperationException("Max Tokens 必须是整数");
        var id = (_profiles.SelectedItem as ProfileEntry)?.Id;
        var result = await _api.SaveNamedModelProfileAsync(new
        {
            id, name = _name.Text?.Trim(), base_url = _url.Text?.Trim(),
            model = _model.Text?.Trim(), api_key = _key.Text?.Trim(), max_tokens = tokens,
        });
        var savedId = Value(result, "id");
        if (string.IsNullOrWhiteSpace(savedId)) throw new InvalidOperationException("服务端未返回配置 ID");
        _key.Text = "";
        await LoadAsync();
        SelectProfile(savedId);
        return savedId;
    }

    private async Task SaveProfileAsync()
    {
        await SaveProfileCoreAsync();
        _status.Text = "配置已保存。如果这套配置原本在使用，修改已同步到下一次分析；否则需点击「保存并应用到选定阶段」。";
    }

    private async Task SaveAndActivateAsync()
    {
        var id = await SaveProfileCoreAsync();
        var slot = SelectedStage();
        if (slot == "lite+pro")
        {
            await _api.ActivateNamedModelProfileAsync("lite", id);
            await _api.ActivateNamedModelProfileAsync("pro", id);
            await LoadAsync();
            SelectProfile(id);
            _status.Text = "已保存并同时应用到 LITE 与 PRO。新分析任务将使用更新后的连接，已开始的任务不会切换。";
            return;
        }
        await _api.ActivateNamedModelProfileAsync(slot, id);
        await LoadAsync();
        SelectProfile(id);
        _status.Text = slot == "vision"
            ? "已保存并应用 Vision 配置，同时启用按需图片分析；实际发送图片仍需要研究者明确确认。"
            : $"已保存并应用到 {slot.ToUpperInvariant()}。新分析任务使用更新后的连接，已开始的任务不会切换。";
    }

    private async Task SaveNetworkAsync()
    {
        await _api.SaveModelCenterNetworkAsync(new
        {
            download_mode = SelectedMode(_downloadMode), download_proxy = _downloadProxy.Text ?? "",
            ai_mode = SelectedMode(_aiMode), ai_proxy = _aiProxy.Text ?? "",
        });
        _status.Text = "网络设置已保存。新下载与新 AI 请求使用相应的代理配置。";
    }

    private async Task SaveEnhancementsAsync()
    {
        await _api.SaveModelCenterEnhancementsAsync(_formulaEnabled.IsChecked == true, _visionEnabled.IsChecked == true);
        await LoadAsync();
        _status.Text = "公式 / 图片开关已保存；不会覆盖 Vision 的 API Key、Base URL 或模型 ID。";
    }

    private async Task ImportExistingAsync()
    {
        var result = await _api.ImportExistingNamedModelProfilesAsync();
        var count = result.GetProperty("imported").GetArrayLength();
        await LoadAsync();
        _status.Text = count > 0
            ? $"已从原有加密配置导入 {count} 套连接。原来生效的模型保持不变，可以逐个分配 Lite / Pro / Vision。"
            : "现有连接均已存在于配置列表中，未重复导入。";
    }

    private async Task DeleteProfileAsync()
    {
        if (_profiles.SelectedItem is not ProfileEntry p) return;
        await _api.DeleteNamedModelProfileAsync(p.Id);
        await LoadAsync();
        _status.Text = "已删除未使用的配置。当前生效的配置不能删除；先切换至其他配置。";
    }

    private async Task DiscoverRemoteModelsAsync()
    {
        var baseUrl = _url.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("请先填写 Base URL（或点击上方服务商快捷预设）后再读取模型列表。");
        }
        var enteredKey = _key.Text?.Trim();
        var selectedId = (_profiles.SelectedItem as ProfileEntry)?.Id;

        _discoverModelsButton.IsEnabled = false;
        _discoverModelsButton.Content = "读取中…";
        _status.Text = "正在向服务商只读查询可用模型列表（不会保存密钥，不产生对话计费）…";
        try
        {
            var models = await _api.DiscoverProviderModelsAsync(baseUrl, enteredKey, selectedId);
            var values = models.GetProperty("models").EnumerateArray()
                .Select(element => element.GetString() ?? "")
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (values.Length == 0)
            {
                ResetRemoteModels();
                _status.Text = "服务商未返回公开模型列表，请直接在上方「Model ID」框手动填写模型 ID。";
                return;
            }

            _remoteModelsHint.Text = $"已发现 {values.Length} 个可用模型（点击下方菜单选择后会自动填入上方 Model ID）：";
            _remoteModels.ItemsSource = values;
            _remoteModels.IsVisible = true;
            _remoteModelsContainer.IsVisible = true;

            var currentModel = _model.Text?.Trim() ?? "";
            if (!string.IsNullOrEmpty(currentModel) && values.Contains(currentModel, StringComparer.Ordinal))
            {
                _remoteModels.SelectedItem = currentModel;
            }
            else if (string.IsNullOrEmpty(currentModel) && values.Length == 1)
            {
                _remoteModels.SelectedIndex = 0;
            }
            else
            {
                _remoteModels.SelectedIndex = -1;
            }
            _status.Text = $"已读取 {values.Length} 个可用模型，请在下方下拉菜单中选择一个 Model ID。";
        }
        finally
        {
            _discoverModelsButton.Content = "从服务商读取模型列表";
            _discoverModelsButton.IsEnabled = true;
        }
    }

    private async Task TestProfileAsync()
    {
        if (_profiles.SelectedItem is not ProfileEntry p)
        {
            throw new InvalidOperationException("请先点击「仅保存到配置列表」或「保存并应用到选定阶段」，再测试连接。");
        }
        if (HasUnsavedChangesFor(p))
        {
            throw new InvalidOperationException("检测到表单有未保存修改，请先保存配置后再测试连接，避免误测旧参数。");
        }
        _status.Text = "正在发送一次短 JSON 测试请求（可能计费，不会发送论文内容）…";
        await _api.TestNamedModelProfileAsync(p.Id);
        _status.Text = "连接测试通过：模型接受了 Chat Completions JSON 请求。";
    }

    private async Task SetModelModeAsync()
    {
        await _api.SetManagedDoclingModelModeAsync(_useManagedModels.IsChecked == true);
        await LoadAsync();
        _status.Text = _useManagedModels.IsChecked == true
            ? "已开启已验证的托管模型；新解析任务使用该模型。"
            : "已恢复旧版缓存机制，不删除现有权重。";
    }

    private static string DescribeDoclingJobKind(string kind) => kind switch
    {
        "docling-engine-install" => "安装独立 Docling 引擎（CPU 版）",
        "docling-engine-verify" => "验证本地 Docling 引擎",
        "docling-model-download" => "下载并离线验证 Docling 模型权重",
        "docling-model-verify" => "离线验证已有 Docling 模型权重",
        _ => "Docling 后台任务",
    };

    private void SetBadgeStyle(string bgKey, string fgKey, string text)
    {
        BindDynamicBrush(_jobBadgeBorder, Border.BackgroundProperty, bgKey);
        BindDynamicBrush(_jobBadgeText, TextBlock.ForegroundProperty, fgKey);
        _jobBadgeText.Text = text;
    }

    private void SetStepPills(int currentStep, bool allDone, bool failed)
    {
        for (var i = 0; i < EngineStepNames.Length; i++)
        {
            var stepNumber = i + 1;
            var border = _stepPillBorders[i];
            var label = _stepPillLabels[i];
            if (allDone || stepNumber < currentStep)
            {
                label.Text = "✓ " + EngineStepNames[i];
                BindDynamicBrush(border, Border.BackgroundProperty, "EmeraldSoftBrush");
                BindDynamicBrush(label, TextBlock.ForegroundProperty, "EmeraldInkBrush");
            }
            else if (stepNumber == currentStep)
            {
                if (failed)
                {
                    label.Text = "✕ " + EngineStepNames[i];
                    BindDynamicBrush(border, Border.BackgroundProperty, "RedSoftBrush");
                    BindDynamicBrush(label, TextBlock.ForegroundProperty, "RedInkBrush");
                }
                else
                {
                    label.Text = "● " + EngineStepNames[i];
                    BindDynamicBrush(border, Border.BackgroundProperty, "TonalFillBrush");
                    BindDynamicBrush(label, TextBlock.ForegroundProperty, "OnTonalFillBrush");
                }
            }
            else
            {
                label.Text = EngineStepNames[i];
                BindDynamicBrush(border, Border.BackgroundProperty, "SurfaceContainerHighBrush");
                BindDynamicBrush(label, TextBlock.ForegroundProperty, "InkSecondaryBrush");
            }
        }
    }

    private void UpdateElapsedBadge()
    {
        if (string.IsNullOrEmpty(_activeDoclingJobId) || _activeJobStartedAt is null)
        {
            return;
        }
        var elapsed = DateTimeOffset.UtcNow - _activeJobStartedAt.Value;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var text = $"进行中 · {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        _jobBadgeText.Text = text;
    }

    private void MountDoclingJobPanelForKind(string kind)
    {
        var isModelJob = kind is "docling-model-download" or "docling-model-verify";
        var target = isModelJob ? _modelJobHost : _engineJobHost;
        var other = isModelJob ? _engineJobHost : _modelJobHost;
        if (other.Content is not null)
        {
            other.Content = null;
        }
        other.IsVisible = false;
        if (!ReferenceEquals(target.Content, _doclingJobPanel))
        {
            target.Content = _doclingJobPanel;
        }
        target.IsVisible = true;
    }

    private void UpdateFooterVisibility()
    {
        if (_footer is null || _tabs is null || _doclingJobPanel is null)
        {
            return;
        }
        // 在「Docling / 增强」页且进度面板展开时隐藏底部重复状态框，避免上下窗口重复显示同一行日志
        var showingInlineDoclingPanel = _tabs.SelectedIndex == 2 && _doclingJobPanel.IsVisible;
        _footer.IsVisible = !showingInlineDoclingPanel;
    }

    private void RenderDoclingJobSnapshot(JobSnapshot snapshot)
    {
        var isEngineInstall = snapshot.Kind == "docling-engine-install";
        _stepPillsPanel.IsVisible = isEngineInstall;
        MountDoclingJobPanelForKind(snapshot.Kind);
        _doclingJobPanel.IsVisible = true;
        UpdateFooterVisibility();

        if (_activeJobStartedAt is null &&
            DateTimeOffset.TryParse(snapshot.StartedAt ?? snapshot.CreatedAt, out var parsedStart))
        {
            _activeJobStartedAt = parsedStart;
        }

        var latest = snapshot.Messages.LastOrDefault() ?? "";
        var detectedStep = 0;
        if (isEngineInstall)
        {
            for (var i = snapshot.Messages.Count - 1; i >= 0; i--)
            {
                var match = StepTagRegex.Match(snapshot.Messages[i]);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var step))
                {
                    detectedStep = Math.Clamp(step, 1, 4);
                    break;
                }
            }
            if (detectedStep == 0 && snapshot.Status == "running")
            {
                detectedStep = 1;
            }
        }

        double percent;
        if (snapshot.Status == "done")
        {
            percent = 100;
        }
        else if (isEngineInstall)
        {
            percent = snapshot.Status == "queued"
                ? 5
                : detectedStep switch
                {
                    1 => 15,
                    2 => 45,
                    3 => 75,
                    4 => 92,
                    _ => 10,
                };
        }
        else if (snapshot.Kind == "docling-model-download")
        {
            var joined = string.Join("\n", snapshot.Messages);
            percent = snapshot.Status == "queued"
                ? 5
                : joined.Contains("离线自检", StringComparison.Ordinal) || joined.Contains("verification", StringComparison.OrdinalIgnoreCase)
                    ? 82
                    : 42;
        }
        else
        {
            percent = snapshot.Status == "queued" ? 10 : 60;
        }

        _jobProgressBar.IsIndeterminate = false;
        _jobProgressBar.Value = percent;
        _jobPercentText.Text = $"{(int)Math.Round(percent)}%";

        var kindTitle = DescribeDoclingJobKind(snapshot.Kind);
        if (isEngineInstall && detectedStep is >= 1 and <= 4 && !snapshot.IsFinished)
        {
            _jobTitleText.Text = $"{kindTitle} · 第 {detectedStep}/4 步：{EngineStepNames[detectedStep - 1][3..]}";
        }
        else
        {
            _jobTitleText.Text = kindTitle;
        }

        if (snapshot.Status == "done")
        {
            SetStepPills(4, allDone: true, failed: false);
            SetBadgeStyle("EmeraldSoftBrush", "EmeraldInkBrush", "已完成");
            _cancelJobButton.IsVisible = false;
            _dismissJobPanelButton.IsVisible = true;
        }
        else if (snapshot.Status == "cancelled")
        {
            SetStepPills(Math.Max(1, detectedStep), allDone: false, failed: true);
            SetBadgeStyle("AmberSoftBrush", "AmberInkBrush", "已取消");
            _cancelJobButton.IsVisible = false;
            _dismissJobPanelButton.IsVisible = true;
        }
        else if (snapshot.Status == "error")
        {
            SetStepPills(Math.Max(1, detectedStep), allDone: false, failed: true);
            SetBadgeStyle("RedSoftBrush", "RedInkBrush", "执行失败");
            _cancelJobButton.IsVisible = false;
            _dismissJobPanelButton.IsVisible = true;
        }
        else if (snapshot.CancelRequested)
        {
            SetStepPills(Math.Max(1, detectedStep), allDone: false, failed: false);
            SetBadgeStyle("AmberSoftBrush", "AmberInkBrush", "正在取消…");
            _cancelJobButton.IsVisible = true;
            _cancelJobButton.IsEnabled = false;
            _dismissJobPanelButton.IsVisible = false;
        }
        else
        {
            SetStepPills(detectedStep, allDone: false, failed: false);
            SetBadgeStyle("TonalFillBrush", "OnTonalFillBrush", snapshot.Status == "queued" ? "排队中" : "进行中");
            if (snapshot.Status == "running")
            {
                UpdateElapsedBadge();
            }
            _cancelJobButton.IsVisible = true;
            _cancelJobButton.IsEnabled = true;
            _dismissJobPanelButton.IsVisible = false;
        }

        var logLines = new List<string>(snapshot.Messages);
        if (snapshot.Status == "error" && !string.IsNullOrWhiteSpace(snapshot.Error))
        {
            logLines.Add("错误详情：" + snapshot.Error);
        }
        var logText = logLines.Count > 0
            ? string.Join(Environment.NewLine, logLines)
            : "任务已提交，正在等待后台工作线程启动…";
        if (!string.Equals(_jobLogBox.Text, logText, StringComparison.Ordinal))
        {
            _jobLogBox.Text = logText;
            _jobLogBox.CaretIndex = logText.Length;
        }

        if (!string.IsNullOrWhiteSpace(latest))
        {
            _status.Text = latest;
        }
    }

    private async Task WatchDoclingJobAsync(string jobId, string kind, JobSnapshot? initialSnapshot = null)
    {
        if (_activeDoclingJobId == jobId)
        {
            return;
        }
        _jobWatchCts?.Cancel();
        _jobWatchCts?.Dispose();
        _jobWatchCts = new CancellationTokenSource();
        var watchToken = _jobWatchCts.Token;

        _activeDoclingJobId = jobId;
        _activeJobStartedAt = initialSnapshot is not null &&
            DateTimeOffset.TryParse(initialSnapshot.StartedAt ?? initialSnapshot.CreatedAt, out var ts)
            ? ts
            : DateTimeOffset.UtcNow;

        UpdateDoclingActionButtons();
        _elapsedTimer.Start();

        RenderDoclingJobSnapshot(initialSnapshot ?? new JobSnapshot
        {
            Id = jobId,
            Kind = kind,
            Status = "running",
            Messages = [$"已启动任务：{DescribeDoclingJobKind(kind)}…"],
        });

        try
        {
            var finalSnapshot = await _api.WaitForJobAsync(
                jobId,
                snapshot => Dispatcher.UIThread.Post(() => RenderDoclingJobSnapshot(snapshot)),
                watchToken);
            RenderDoclingJobSnapshot(finalSnapshot);
            _activeDoclingJobId = null;
            _elapsedTimer.Stop();
            UpdateDoclingActionButtons();
            await LoadAsync();
            _status.Text = kind switch
            {
                "docling-engine-install" => "本地 CPU-only Docling 引擎安装并自检通过，现在可以直接导入并解析 PDF 论文。",
                "docling-engine-verify" => "本地 Docling 引擎验证通过。",
                "docling-model-download" => "Docling 离线模型权重下载与离线 PDF/OCR 验证成功。",
                "docling-model-verify" => "已有 Docling 离线模型权重验证通过。",
                _ => "Docling 后台任务已完成。",
            };
        }
        catch (SraJobCancelledException)
        {
            _activeDoclingJobId = null;
            _elapsedTimer.Stop();
            UpdateDoclingActionButtons();
            try
            {
                var latest = await _api.GetJobAsync(jobId);
                RenderDoclingJobSnapshot(latest);
            }
            catch
            {
                SetBadgeStyle("AmberSoftBrush", "AmberInkBrush", "已取消");
                _cancelJobButton.IsVisible = false;
                _dismissJobPanelButton.IsVisible = true;
            }
            await LoadAsync();
            _status.Text = $"已取消「{DescribeDoclingJobKind(kind)}」任务，后台进程已终止。";
        }
        catch (OperationCanceledException) when (watchToken.IsCancellationRequested)
        {
            // 窗口关闭导致前端停止监听；后台任务仍继续执行
            _elapsedTimer.Stop();
        }
        catch (Exception ex)
        {
            _activeDoclingJobId = null;
            _elapsedTimer.Stop();
            UpdateDoclingActionButtons();
            try
            {
                var latest = await _api.GetJobAsync(jobId);
                RenderDoclingJobSnapshot(latest);
            }
            catch
            {
                SetBadgeStyle("RedSoftBrush", "RedInkBrush", "执行失败");
                _cancelJobButton.IsVisible = false;
                _dismissJobPanelButton.IsVisible = true;
            }
            await LoadAsync();
            _status.Text = "操作失败：" + ex.Message;
        }
    }

    private void DismissJobPanel()
    {
        _doclingJobPanel.IsVisible = false;
        _engineJobHost.IsVisible = false;
        _modelJobHost.IsVisible = false;
        UpdateFooterVisibility();
    }

    private async Task CancelActiveDoclingJobAsync()
    {
        var jobId = _activeDoclingJobId;
        if (string.IsNullOrEmpty(jobId))
        {
            return;
        }
        _cancelJobButton.IsEnabled = false;
        SetBadgeStyle("AmberSoftBrush", "AmberInkBrush", "正在取消…");
        _status.Text = "正在取消当前任务并终止后台子进程（通常 2–4 秒内完成）…";
        var updated = await _api.CancelJobAsync(jobId);
        RenderDoclingJobSnapshot(updated);
    }

    private async Task InstallDoclingEngineAsync()
    {
        var mirror = SelectedMirrorPreset();
        var customIndex = _customPypiIndex.Text?.Trim() ?? "";
        _status.Text = "正在启动独立 CPU-only Docling 引擎安装任务（自动复用网络代理设置）…";
        var accepted = await _api.StartInstallDoclingEngineAsync(mirror, customIndex);
        await WatchDoclingJobAsync(accepted.JobId, "docling-engine-install");
    }

    private async Task VerifyDoclingEngineAsync()
    {
        _status.Text = "正在独立离线进程中验证本地 Docling 引擎…";
        var accepted = await _api.StartVerifyDoclingEngineAsync();
        await WatchDoclingJobAsync(accepted.JobId, "docling-engine-verify");
    }

    private async Task UninstallDoclingEngineAsync()
    {
        var confirm = new ConfirmWindow(
            "清理独立 Docling 引擎",
            "将删除 SRA 专属目录下按需安装的独立 Docling 虚拟环境以释放磁盘空间。\n\n不会删除你的论文库、PDF、笔记、Paper Card 或模型配置，之后随时可再次一键安装。继续？",
            "确认清理");
        if (!await confirm.ShowDialog<bool>(this)) return;
        await _api.DeleteDoclingEngineAsync();
        await LoadAsync();
        _status.Text = "已清理独立托管 Docling 引擎目录。";
    }

    private async Task StartModelOperationAsync(bool download)
    {
        var kind = download ? "docling-model-download" : "docling-model-verify";
        _status.Text = download ? "正在请求下载并离线验证 Docling 模型权重…" : "正在验证已有离线模型权重…";
        var accepted = await _api.StartDoclingModelOperationAsync(download, _includeFormula.IsChecked == true);
        await WatchDoclingJobAsync(accepted.JobId, kind);
    }
}
