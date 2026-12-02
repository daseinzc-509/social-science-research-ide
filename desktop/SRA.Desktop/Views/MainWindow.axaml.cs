using System.Diagnostics;
using System.Text.Json;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SRA.Desktop.Models;
using SRA.Desktop.ViewModels;

namespace SRA.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // Explicit subscription avoids Avalonia XAML event-handler resolution
        // failures (AVLN3000) for the model-center launcher.
        ModelCenterLaunchButton.Click += OpenModelCenter_Click;
        AttachEvidenceNavigation();
        AttachClaimReviewNavigation();
        AttachDragAndDrop();
        KeyDown += MainWindow_KeyDown;
        NavigateTo("papers");
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;
    private string? _dataFolder;
    private string? _configFolder;
    private string? _cacheFolder;
    private string? _engineFolder;



    private void NavigateTo(string page)
    {
        PapersPage.IsVisible = page == "papers";
        BooksPage.IsVisible = page == "books";
        ProjectsPage.IsVisible = page == "projects";
        TasksPage.IsVisible = page == "tasks";
        HealthPage.IsVisible = page == "health";
        SettingsPage.IsVisible = page == "settings";

        SetSelected(PapersNav, page == "papers");
        SetSelected(TasksNav, page == "tasks");
        SetSelected(HealthNav, page == "health");
        SetSelected(SettingsNav, page == "settings");

        bool showLibrary = page == "papers";
        SidebarPane.IsVisible = showLibrary;
        WorkspaceBody.ColumnDefinitions[0].Width = new GridLength(showLibrary ? 312 : 0);
    }

    /// <summary>
    /// 绑定全局高频快捷键：Ctrl+F 搜索、Ctrl+Shift+F 跨论文全文检索面板、Ctrl+/ 专注阅读开关、Ctrl+O 导入 PDF、Esc 清空检索。
    /// </summary>
    private async void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is null) return;
        var modifiers = e.KeyModifiers;
        if (modifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.F)
        {
            NavigateTo("papers");
            await ViewModel.OpenFullTextSearchPanelAsync();
            FullTextSearchInput.Focus();
            FullTextSearchInput.SelectAll();
            e.Handled = true;
            return;
        }
        if (modifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.F)
            {
                NavigateTo("papers");
                LibrarySearchBox.Focus();
                LibrarySearchBox.SelectAll();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.OemQuestion or Key.Divide)
            {
                ViewModel.ShowInspector = !ViewModel.ShowInspector;
                e.Handled = true;
                return;
            }
            if (e.Key == Key.O)
            {
                ImportPdf_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }
        else if (modifiers == KeyModifiers.None && e.Key == Key.Escape && ViewModel.HasSearchText)
        {
            ViewModel.SearchText = "";
            e.Handled = true;
        }
    }

    /// <summary>
    /// 支持将单个 PDF、多篇 PDF 或文件夹直接拖放到主窗口导入研究库。
    /// </summary>
    private void AttachDragAndDrop()
    {
        AddHandler(DragDrop.DragEnterEvent, OnWindowDragOver);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnWindowDragLeave);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        var hasItems = files is not null && files.Length > 0;
        e.DragEffects = hasItems ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = hasItems;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object? sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= Bounds.Width || pos.Y >= Bounds.Height)
        {
            DropOverlay.IsVisible = false;
        }
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        e.Handled = true;
        if (ViewModel is null) return;

        var items = e.DataTransfer.TryGetFiles();
        if (items is null || items.Length == 0) return;

        var pdfFiles = new List<(IStorageFile? StorageFile, string? LocalPath, string Name)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item is IStorageFile file)
            {
                if (!file.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) continue;
                var local = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(local) && !seenPaths.Add(local)) continue;
                pdfFiles.Add((file, local, file.Name));
            }
            else if (item is IStorageFolder folder)
            {
                var localDir = folder.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(localDir) || !Directory.Exists(localDir)) continue;
                foreach (var path in Directory.EnumerateFiles(localDir, "*.pdf", SearchOption.AllDirectories))
                {
                    if (seenPaths.Add(path))
                    {
                        pdfFiles.Add((null, path, Path.GetFileName(path)));
                    }
                    if (pdfFiles.Count >= 200) break;
                }
            }
            if (pdfFiles.Count >= 200) break;
        }

        if (pdfFiles.Count == 0)
        {
            ViewModel.StatusText = "未检测到 PDF 文件，请拖入单个/多个 PDF 或包含 PDF 的文件夹。";
            return;
        }

        NavigateTo("papers");
        if (!await EnsureDoclingEngineReadyBeforeImportAsync()) return;
        var targetProjectId = ViewModel.IsProjectScopeActive ? ViewModel.ActiveProject?.Id : null;
        if (pdfFiles.Count == 1)
        {
            var entry = pdfFiles[0];
            try
            {
                await using Stream stream = entry.StorageFile is not null
                    ? await entry.StorageFile.OpenReadAsync()
                    : File.OpenRead(entry.LocalPath!);
                await ViewModel.ImportPdfAsync(stream, entry.Name, targetProjectId);
            }
            catch (Exception ex)
            {
                ViewModel.StatusText = "拖放导入 PDF 失败：" + ex.Message;
            }
            return;
        }

        var uploads = new List<(Stream Stream, string FileName)>();
        try
        {
            foreach (var entry in pdfFiles.Take(200))
            {
                Stream stream = entry.StorageFile is not null
                    ? await entry.StorageFile.OpenReadAsync()
                    : File.OpenRead(entry.LocalPath!);
                uploads.Add((stream, entry.Name));
            }
            await ViewModel.ImportBatchAsync(uploads, $"拖放导入 {uploads.Count} 个 PDF", targetProjectId);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = "批量拖放导入失败：" + ex.Message;
        }
        finally
        {
            foreach (var (stream, _) in uploads) stream.Dispose();
        }
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.Classes.Remove("selected");
        if (selected) button.Classes.Add("selected");
    }

    private void PapersNav_Click(object? sender, RoutedEventArgs e) => NavigateTo("papers");

    private async void TasksNav_Click(object? sender, RoutedEventArgs e)
    {
        NavigateTo("tasks");
        if (ViewModel is not null) await ViewModel.LoadDashboardAsync();
    }

    private async void HealthNav_Click(object? sender, RoutedEventArgs e)
    {
        NavigateTo("health");
        if (ViewModel is not null) await ViewModel.RunDoctorAsync(false);
    }

    private async void SettingsNav_Click(object? sender, RoutedEventArgs e)
    {
        NavigateTo("settings");
        await RefreshStorageInventoryAsync();
    }

    private void MinimizeWindow_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void ToggleMaximizeWindow_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object? sender, RoutedEventArgs e) => Close();

    private async void RefreshDashboard_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.LoadDashboardAsync();
    }

    private async void BatchAnalyzePage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.RunBatchAnalysisAsync();
    }

    private async void BatchReferencesPage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.RunBatchReferencesAsync();
    }

    private async void CancelJob_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.CancelActiveJobAsync();
    }

    private void ClearBatchJobItems_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ClearBatchJobItems();
    }

    private async void QuickDoctorPage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.RunDoctorAsync(false);
    }

    private async void DeepDoctorPage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.RunDoctorAsync(true);
    }

    private async void PreviewPrunePage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.PreviewPruneCacheAsync();
    }

    private async void ApplyPrunePage_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var confirm = new ConfirmWindow(
            "清理旧模型缓存",
            "只删除旧 prompt 版本的模型缓存，不删除 PDF、Paper Card、source blocks 或 notes。继续？",
            "清理缓存"
        );
        if (!await confirm.ShowDialog<bool>(this)) return;
        await ViewModel.ApplyPruneCacheAsync();
    }

    private async void ExportLiteBackup_Click(object? sender, RoutedEventArgs e)
        => await ExportBackupFlowAsync(includePdfs: false);

    private async void ExportFullBackup_Click(object? sender, RoutedEventArgs e)
        => await ExportBackupFlowAsync(includePdfs: true);

    private async Task ExportBackupFlowAsync(bool includePdfs)
    {
        if (ViewModel is null || !StorageProvider.CanSave) return;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var suffix = includePdfs ? "full" : "lite";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = includePdfs ? "导出完整研究库归档备份（含 PDF）" : "导出轻量研究库备份（数据库+笔记+审定）",
            SuggestedFileName = $"sra-library-backup-{suffix}-{stamp}.zip",
            DefaultExtension = "zip",
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await ViewModel.ExportBackupArchiveAsync(includePdfs, stream, file.Name);
    }

    private async void VerifyBackup_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要校验的研究库备份包 (.zip)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SRA 研究库备份 (.zip)") { Patterns = ["*.zip"] },
            ],
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        await ViewModel.VerifyBackupArchiveAsync(stream, files[0].Name);
    }

    private void ToggleInspector_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.ShowInspector = !ViewModel.ShowInspector;
    }

    private async void CheckForUpdates_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) await ViewModel.CheckForUpdatesAsync();
    }

    private async void OpenUpdateRelease_Click(object? sender, RoutedEventArgs e)
    {
        var url = ViewModel?.UpdateReleaseUrl;
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !uri.AbsoluteUri.StartsWith("https://github.com/daseinzc-509/social-science-research-ide/releases/tag/", StringComparison.OrdinalIgnoreCase))
            return;
        await Launcher.LaunchUriAsync(uri);
    }

    private async void OpenModelCenter_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var window = new ModelCenterWindow(ViewModel.Api);
        await window.ShowDialog(this);
    }

    private async Task<bool> EnsureDoclingEngineReadyBeforeImportAsync()
    {
        if (ViewModel is null) return false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var status = await ViewModel.Api.GetDoclingEngineStatusAsync(cts.Token);
            if (status.TryGetProperty("ready", out var readyProp) && readyProp.GetBoolean())
            {
                return true;
            }
        }
        catch
        {
            // 若旧版后端未实现 /engine 或瞬时超时，放行由后端实际导入逻辑返回具体错误
            return true;
        }

        var prompt = new ConfirmWindow(
            "需要安装本地 Docling 解析引擎",
            "当前精简版尚未安装本地 Docling 解析引擎，暂时无法解析 PDF 论文。\n\n点击「前往安装」将直接打开「模型配置中心 → Docling / 增强」，支持一键下载安装 CPU-only Docling（自动复用网络代理设置并支持国内镜像）。",
            "前往安装");
        if (await prompt.ShowDialog<bool>(this))
        {
            var window = new ModelCenterWindow(ViewModel.Api, initialTabIndex: 2);
            await window.ShowDialog(this);
        }
        return false;
    }

    private async void RefreshStorage_Click(object? sender, RoutedEventArgs e)
        => await RefreshStorageInventoryAsync();

    private async Task RefreshStorageInventoryAsync()
    {
        InstalledProgramPathText.Text = AppContext.BaseDirectory;
        _dataFolder = null;
        _configFolder = null;
        _cacheFolder = null;
        _engineFolder = null;
        DataStoragePathText.Text = "正在查询后端实际存储位置...";
        CacheStoragePathText.Text = "—";
        EngineStoragePathText.Text = "—";
        StorageSizeText.Text = "";
        if (ViewModel is null) return;
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await ViewModel.Api.GetStorageInventoryAsync(cancellation.Token);
            _dataFolder = result.GetProperty("data_dir").GetString();
            _configFolder = result.GetProperty("config_dir").GetString();
            _cacheFolder = result.GetProperty("cache_dir").GetString();
            _engineFolder = result.TryGetProperty("engine_dir", out var engineDirProp)
                ? engineDirProp.GetString()
                : null;
            var managed = result.GetProperty("data_managed").GetBoolean();
            DataStoragePathText.Text = (_dataFolder ?? "—") +
                (managed ? "  [SRA 专属位置]" : "  [自定义/旧版目录，卸载不会删除]");
            CacheStoragePathText.Text = _cacheFolder ?? "—";
            EngineStoragePathText.Text = _engineFolder ?? "—";
            var usage = result.GetProperty("usage");
            long engineBytes = usage.TryGetProperty("engine", out var engineUsage)
                && engineUsage.TryGetProperty("bytes", out var engineBytesProp)
                ? engineBytesProp.GetInt64()
                : 0;
            StorageSizeText.Text = $"论文库 {PrettyBytes(usage.GetProperty("data").GetProperty("bytes").GetInt64())} · " +
                $"配置 {PrettyBytes(usage.GetProperty("config").GetProperty("bytes").GetInt64())} · " +
                $"SRA 缓存 {PrettyBytes(usage.GetProperty("cache").GetProperty("bytes").GetInt64())} · " +
                $"解析引擎 {PrettyBytes(engineBytes)}";
        }
        catch (Exception ex)
        {
            DataStoragePathText.Text = "暂时无法从运行中的 Python 后端获取实际存储路径。";
            CacheStoragePathText.Text = "连接后端后点击「刷新占用信息」。";
            EngineStoragePathText.Text = "—";
            StorageSizeText.Text = ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
        }
    }

    private static string PrettyBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1048576.0:F1} MB";
        return $"{bytes / 1073741824.0:F2} GB";
    }

    private void OpenProgramDir_Click(object? sender, RoutedEventArgs e)
        => OpenFolder(AppContext.BaseDirectory);

    private void OpenDataDir_Click(object? sender, RoutedEventArgs e)
        => OpenFolder(_dataFolder);

    private void OpenConfigDir_Click(object? sender, RoutedEventArgs e)
        => OpenFolder(_configFolder);

    private void OpenCacheDir_Click(object? sender, RoutedEventArgs e)
        => OpenFolder(_cacheFolder);

    private void OpenEngineDir_Click(object? sender, RoutedEventArgs e)
        => OpenFolder(_engineFolder);

    private void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            if (ViewModel is not null) ViewModel.StatusText = "请先刷新存储信息。";
            return;
        }
        try
        {
            // Use the OS shell to open a folder on Windows, instead of passing a
            // space-containing/trailing-backslash path to explorer.exe's own
            // command-line parser (which can open Documents instead).
            // Resolve and validate the directory before launching anything.
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!Directory.Exists(directory))
            {
                if (ViewModel is not null) ViewModel.StatusText = "目录尚未创建：" + directory;
                return;
            }

            ProcessStartInfo start;
            if (OperatingSystem.IsWindows())
            {
                // ShellExecute receives the folder as FileName, not an argument:
                // paths such as D:\SRA\SRA Desktop\ open in Explorer correctly.
                start = new ProcessStartInfo(directory)
                {
                    UseShellExecute = true,
                    Verb = "open",
                };
            }
            else
            {
                // macOS / Linux: pass one literal argument (no shell expansion).
                start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open")
                {
                    UseShellExecute = false,
                };
                start.ArgumentList.Add(directory);
            }
            using var process = Process.Start(start);
        }
        catch (Exception ex)
        {
            if (ViewModel is not null) ViewModel.StatusText = "无法打开目录：" + ex.Message;
        }
    }

    private async void ImportPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen) return;
        if (!await EnsureDoclingEngineReadyBeforeImportAsync()) return;
        var targetProjectId = ViewModel.IsProjectScopeActive ? ViewModel.ActiveProject?.Id : null;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入论文 PDF",
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.Pdf],
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        await ViewModel.ImportPdfAsync(stream, files[0].Name, targetProjectId);
    }

    private async void BatchImport_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen) return;
        if (!await EnsureDoclingEngineReadyBeforeImportAsync()) return;
        var targetProjectId = ViewModel.IsProjectScopeActive ? ViewModel.ActiveProject?.Id : null;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "批量选择论文 PDF",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.Pdf],
        });
        if (files.Count == 0) return;

        var uploads = new List<(Stream Stream, string FileName)>();
        try
        {
            foreach (var file in files.Take(200))
            {
                uploads.Add((await file.OpenReadAsync(), file.Name));
            }
            await ViewModel.ImportBatchAsync(uploads, $"批量导入 {uploads.Count} 个 PDF", targetProjectId);
        }
        finally
        {
            foreach (var (stream, _) in uploads) stream.Dispose();
        }
    }

    private async void FolderImport_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanPickFolder) return;
        if (!await EnsureDoclingEngineReadyBeforeImportAsync()) return;
        var targetProjectId = ViewModel.IsProjectScopeActive ? ViewModel.ActiveProject?.Id : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择包含 PDF 的文件夹",
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;
        var localPath = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            ViewModel.StatusText = "当前平台无法获得该文件夹的本地路径。";
            return;
        }

        var paths = Directory.EnumerateFiles(localPath, "*.pdf", SearchOption.AllDirectories).Take(200).ToList();
        if (paths.Count == 0)
        {
            ViewModel.StatusText = "所选文件夹中没有检测到 PDF。";
            return;
        }

        var uploads = new List<(Stream Stream, string FileName)>();
        try
        {
            foreach (var path in paths)
            {
                uploads.Add((File.OpenRead(path), Path.GetFileName(path)));
            }
            await ViewModel.ImportBatchAsync(uploads, $"从文件夹导入 {uploads.Count} 个 PDF", targetProjectId);
        }
        finally
        {
            foreach (var (stream, _) in uploads) stream.Dispose();
        }
    }

    private async void Analyze_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.HasSelection) return;
        var dialog = new AnalyzeWindow(ViewModel.ResearchContext, ViewModel.ExcludeAfterText);
        var result = await dialog.ShowDialog<AnalysisDialogResult?>(this);
        if (result is null) return;
        await ViewModel.AnalyzeAsync(new AnalysisRequest
        {
            ResearchContext = result.ResearchContext,
            ExcludeAfterText = result.ExcludeAfterText,
            Force = result.Force,
        });
    }

    private async void Reparse_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || ViewModel.SelectedPaper is null) return;
        var confirm = new ConfirmWindow(
            "重建解析",
            "重新调用 PDF 解析器并替换 source blocks，同时清除旧 Paper Card 与模型缓存。原 PDF 和手动元数据修订会保留。继续？",
            "重建解析"
        );
        if (!await confirm.ShowDialog<bool>(this)) return;
        await ViewModel.ReparseAsync();
    }

    private async void EditMetadata_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null || ViewModel.SelectedDetail is null) return;
        var window = new MetadataWindow(ViewModel.Api, ViewModel.SelectedPaper.Id, ViewModel.SelectedDetail);
        var changed = await window.ShowDialog<bool>(this);
        if (changed)
        {
            await ViewModel.ReloadSelectedAsync();
            ViewModel.StatusText = "元数据修订已保存。重新分析不会覆盖。";
        }
    }

    private async void ExtractReferences_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        await ViewModel.ExtractReferencesAsync();
    }

    private async void OpenPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        try
        {
            var path = await ViewModel.Api.DownloadPdfForOpenAsync(ViewModel.SelectedPaper.Id);
            await Launcher.LaunchUriAsync(new UriBuilder
            {
                Scheme = Uri.UriSchemeFile,
                Path = path,
            }.Uri);
        }
        catch (Exception exc)
        {
            ViewModel.StatusText = "无法打开 PDF：" + exc.Message;
        }
    }

    private async void DeletePaper_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var name = ViewModel.SelectedPaper.Title;
        var confirm = new ConfirmWindow(
            "删除论文",
            $"永久删除“{name}”？\n\n将删除数据库记录、source blocks、Paper Card、模型缓存、用户笔记，以及 SRA data/papers 中保存的 PDF。此操作不可撤销。",
            "永久删除"
        );
        if (!await confirm.ShowDialog<bool>(this)) return;
        await ViewModel.DeleteSelectedAsync();
    }

    private async void ExportCard_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var content = await ViewModel.Api.GetCardJsonAsync(ViewModel.SelectedPaper.Id);
        await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + "-paper-card.json", content);
    }

    private async void CopyRawCardJson_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.HasCard) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(ViewModel.FullRawCardJson);
        ViewModel.StatusText = "已复制完整 Paper Card JSON 到剪贴板。";
    }

    private void ToggleFullRawCard_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.ToggleFullRawCardView();

    private async void ExportReading_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var content = await ViewModel.Api.GetReadingReportAsync(ViewModel.SelectedPaper.Id);
        await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + "-deep-reading.md", content);
    }

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var content = await ViewModel.Api.GetParsedTextAsync(ViewModel.SelectedPaper.Id);
        await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + "-parsed.txt", content);
    }

    private async void ExportReferencesJson_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var content = await ViewModel.Api.GetReferencesJsonAsync(ViewModel.SelectedPaper.Id);
        await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + "-references.json", content);
    }

    private async void ExportBibtex_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        var content = await ViewModel.Api.GetReferencesBibtexAsync(ViewModel.SelectedPaper.Id);
        await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + "-references.bib", content);
    }

    private async void ExportRis_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedPaper is null) return;
        try
        {
            var content = await ViewModel.Api.GetPaperRisAsync(ViewModel.SelectedPaper.Id);
            await SaveTextAsync(SafeName(ViewModel.SelectedPaper.Title) + ".ris", content);
        }
        catch (Exception exc)
        {
            ViewModel.StatusText = "导出 RIS（NoteExpress）失败：" + exc.Message;
        }
    }

    private async Task SaveTextAsync(string suggestedName, string content)
    {
        if (!StorageProvider.CanSave) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出文件",
            SuggestedFileName = suggestedName,
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content);
        if (ViewModel is not null) ViewModel.StatusText = $"已导出：{file.Name}";
    }

    private async void ModelSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var settingsViewModel = new SettingsWindowViewModel(ViewModel.Api);
        await settingsViewModel.LoadAsync();
        var window = new SettingsWindow { DataContext = settingsViewModel };
        await window.ShowDialog(this);
    }

    private async void Dashboard_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var window = new DashboardWindow(ViewModel.Api);
        await window.ShowDialog(this);
        await ViewModel.RefreshAsync();
    }

    private async void Maintenance_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var window = new MaintenanceWindow(ViewModel.Api);
        await window.ShowDialog(this);
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "paper" : cleaned[..Math.Min(cleaned.Length, 80)];
    }
}
