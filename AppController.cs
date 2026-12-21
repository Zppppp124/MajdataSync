using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using MajdataSync.Sinmai;
using Microsoft.Win32;

namespace MajdataSync;

internal sealed class AppController : IDisposable
{
    private readonly MainWindow? _window;
    private readonly ChartApi _api = new();
    private readonly GameManager _game;
    private AppSettings _settings = SettingsStore.Load();
    private FolderInfo? _folder;
    private CancellationTokenSource? _operation;
    private bool _operationRunning;
    private List<ChartItem> _charts = [];
    private DateTimeOffset? _lastIndexAt;
    private SyncInventory? _inventory;
    private CatalogSummary? _catalogSummary;
    private List<GameHashEntry> _pendingGameUpdates = [];
    private bool _catalogRefreshRunning;

    public AppController(MainWindow? window)
    {
        _window = window;
        _game = new GameManager(_api);
    }

    public async Task InitializeAsync()
    {
        _folder = ResolveChartFolder();
        if (_folder is not null)
        {
            _settings.LastRootPath = _folder.RootPath;
            SettingsStore.Save(_settings);
        }

        await SendAsync("folder", FolderPayload(_folder));
        await SendAsync("chartTarget", new
        {
            target = _settings.ChartTarget,
            folder = _folder?.RootPath ?? ""
        });
        await SendSettingsAsync(firstRun: !_settings.FirstRunCompleted);
        await SendStateAsync();
        await SendSinmaiStatusAsync();
        await LoadCachedCatalogAsync();
        await SendAsync("networkNode", new
        {
            node = "",
            mirrors = Array.Empty<string>(),
            message = "自动选择低延迟节点；下载时会测速并切换。"
        });

        if (_folder is null)
        {
            return;
        }

        await RefreshDashboardAsync();
        _ = MeasureNetworkInBackgroundAsync();
        if (_settings.AutoCheck)
        {
            _ = InitializeCatalogInBackgroundAsync();
        }
    }

    public async Task HandleAsync(string type, JsonElement payload)
    {
        switch (type)
        {
            case "chooseFolder":
                await ChooseFolderAsync();
                break;
            case "detectFolder":
                await DetectFolderAsync();
                break;
            case "openFolder":
                await OpenFolderAsync();
                break;
            case "refresh":
                await RefreshDashboardAsync();
                break;
            case "enableAutoCheck":
                await EnableAutoCheckAsync();
                break;
            case "loadIndex":
                _ = ReloadIndexInBackgroundAsync();
                break;
            case "queryCatalog":
                await SendCatalogPageAsync(payload, CancellationToken.None);
                break;
            case "sync":
                await RunSyncAsync(payload);
                break;
            case "cancel":
                _operation?.Cancel();
                break;
            case "importZip":
                await ImportZipAsync(payload);
                break;
            case "selectZip":
                await SelectZipAsync();
                break;
            case "saveSettings":
                await SaveSettingsAsync(payload);
                break;
            case "saveChartTarget":
                await SaveChartTargetAsync(payload);
                break;
            case "chooseChartFolder":
                await ChooseChartFolderAsync(payload);
                break;
            case "testNetwork":
                await TestNetworkAsync();
                break;
            case "testOnlineSources":
                await TestOnlineSourcesAsync();
                break;
            case "openLogs":
                AppLogger.OpenLogFolder();
                break;
            case "importCache":
                await ImportOnlineCacheAsync(payload);
                break;
            case "syncCacheAll":
                await SyncAllToCacheAsync();
                break;
            case "gameStatus":
                await SendGameStatusAsync();
                break;
            case "chooseGameFolder":
                await ChooseGameFolderAsync();
                break;
            case "chooseChannelFolder":
                await ChooseChannelFolderAsync(payload);
                break;
            case "installGame":
                await InstallGameAsync(payload);
                break;
            case "checkGameUpdate":
                await CheckGameUpdateAsync();
                break;
            case "updateGame":
                await UpdateGameAsync();
                break;
            case "launchGame":
                LaunchGame(payload);
                break;
            case "openGameFolder":
                OpenGameFolder(payload);
                break;
            case "loadSkins":
                await LoadSkinsAsync();
                break;
            case "installSkin":
                await InstallSkinAsync(payload);
                break;
            case "applySkin":
                await ApplySkinAsync(payload);
                break;
            case "loadGameSettings":
                await LoadGameSettingsAsync();
                break;
            case "saveGameSettings":
                await SaveGameSettingsAsync(payload);
                break;
            case "saveGameSource":
                await SaveGameSourceAsync(payload);
                break;
            case "switchGameChannel":
                await SwitchGameChannelAsync(payload);
                break;
            case "openChart":
                OpenChart(payload);
                break;
            case "openSite":
                OpenUrl(payload);
                break;
            case "sinmaiStatus":
                await SendSinmaiStatusAsync();
                break;
            case "chooseSinmaiFolder":
                await ChooseSinmaiFolderAsync();
                break;
            case "detectSinmaiFolder":
                await DetectSinmaiFolderAsync();
                break;
            case "saveSinmaiSettings":
                await SaveSinmaiSettingsAsync(payload);
                break;
            case "convertToSinmai":
                await ConvertToSinmaiAsync(payload);
                break;
            case "convertAllToSinmai":
                await ConvertAllToSinmaiAsync();
                break;
            case "completeTour":
                _settings.FirstRunCompleted = true;
                SettingsStore.Save(_settings);
                await SendAsync("toast", new
                {
                    kind = "info",
                    message = "设置已保存。"
                });
                break;
            case "startIndex":
                _settings.FirstRunCompleted = true;
                SettingsStore.Save(_settings);
                await LoadIndexAsync(useCache: true);
                break;
            case "skipIndex":
                _settings.FirstRunCompleted = true;
                SettingsStore.Save(_settings);
                break;
        }
    }

    private async Task ChooseFolderAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 Majdata 的 Original 文件夹，或游戏根目录",
            Multiselect = false,
            InitialDirectory = _folder?.RootPath ??
                               Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        var folder = FolderDetector.DetectFrom(dialog.FolderName);
        if (folder is null)
        {
            await SendAsync("toast", new
            {
                kind = "error",
                message = "没有识别到 Majdata 目录。请选择 Original 文件夹，或包含 MaiCharts\\Original 的游戏根目录。"
            });
            return;
        }

        await SetFolderAsync(folder);
    }

    private async Task DetectFolderAsync()
    {
        var detected = FolderDetector.DetectNearby(_folder?.GameRoot ?? AppContext.BaseDirectory);
        if (detected is null)
        {
            await SendAsync("toast", new
            {
                kind = "warning",
                message = "没有自动找到 MajdataPlay，请手动选择 Original 文件夹。"
            });
            return;
        }

        await SetFolderAsync(detected);
    }

    private async Task SetFolderAsync(FolderInfo folder)
    {
        _folder = folder;
        _inventory = null;
        _catalogSummary = null;
        _charts = [];
        _lastIndexAt = null;
        _settings.LastRootPath = folder.RootPath;
        SettingsStore.Save(_settings);
        await SendAsync("folder", FolderPayload(folder));
        await SendAsync("chartTarget", new
        {
            target = _settings.ChartTarget,
            folder = folder.RootPath,
            stableRoot = StableGameRoot ?? "",
            prereleaseRoot = PrereleaseGameRoot ?? ""
        });
        await RefreshDashboardAsync();
        await SendAsync("toast", new
        {
            kind = "success",
            message = $"已切换到曲目目录：{folder.RootPath}"
        });
    }

    private async Task SaveSettingsAsync(JsonElement payload)
    {
        _settings.Concurrency = Math.Clamp(
            GetInt(payload, "concurrency", _settings.Concurrency),
            1,
            12);
        _settings.IncludeVideo = GetBool(payload, "includeVideo", _settings.IncludeVideo);
        _settings.AutoCheck = GetBool(payload, "autoCheck", _settings.AutoCheck);
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("useMirrors", out var useMirrors) &&
            useMirrors.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _settings.UseMirrors = useMirrors.GetBoolean();
        }
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("storageTarget", out var storageTarget) &&
            storageTarget.ValueKind == JsonValueKind.String)
        {
            _settings.StorageTarget = ResolveStorageTarget(storageTarget.GetString() ?? "");
        }
        var mode = GetString(payload, "downloadMode");
        if (new[] { "auto", "single", "2", "4" }.Contains(mode))
        {
            _settings.DownloadMode = mode;
        }

        SettingsStore.Save(_settings);
        await SendSettingsAsync();
    }

    private async Task SaveChartTargetAsync(JsonElement payload)
    {
        var target = GetString(payload, "target");
        if (target.Length > 0)
        {
            _settings.ChartTarget = target is "prerelease" or "both" or "sinmai" ? target : "stable";
        }

        if (IsSinmaiMode &&
            (string.IsNullOrWhiteSpace(_settings.SinmaiGameRoot) ||
             !SinmaiDetector.IsGameRoot(_settings.SinmaiGameRoot)))
        {
            await SendAsync("toast", new
            {
                kind = "warning",
                message = "Sinmai 模式需要先在游戏管理里选择 Sinmai 目录（选中 Package 文件夹）。"
            });
        }

        var folder = ResolveChartFolder();
        if (folder is not null)
        {
            _folder = folder;
            if (!IsSinmaiMode)
            {
                _settings.LastRootPath = folder.RootPath;
            }
            SettingsStore.Save(_settings);
            await RefreshDashboardAsync();
            await LoadCatalogAfterFolderChangeAsync();
        }
        else
        {
            await SendAsync("folder", FolderPayload(null));
        }
        await SendAsync("chartTarget", new
        {
            target = _settings.ChartTarget,
            folder = folder?.RootPath ?? "",
            stableRoot = StableGameRoot ?? "",
            prereleaseRoot = PrereleaseGameRoot ?? ""
        });
        await SendGameStatusAsync();
    }

    private async Task ChooseChartFolderAsync(JsonElement payload)
    {
        var channel = GetString(payload, "channel");
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase)
                ? "选择测试版游戏目录"
                : "选择稳定版游戏目录",
            Multiselect = false,
            InitialDirectory = CurrentGameRoot ??
                               Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        var selected = Path.GetFullPath(dialog.FolderName);
        var exe = Directory.GetFiles(selected, "MajdataPlay.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (exe is not null)
        {
            selected = Path.GetDirectoryName(exe)!;
        }
        var prerelease = channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase);
        StoreChannelRoot(prerelease, selected, activateChannel: false);
        await SaveChartTargetAsync(JsonSerializer.SerializeToElement(new
        {
            target = _settings.ChartTarget
        }));
    }

    private FolderInfo? ResolveChartFolder()
    {
        if (IsSinmaiMode)
        {
            return BuildSinmaiStagingFolder();
        }

        var stable = StableGameRoot is { } stableRoot
            ? FolderDetector.DetectFrom(stableRoot)
            : null;
        var prerelease = PrereleaseGameRoot is { } preRoot
            ? FolderDetector.DetectFrom(preRoot)
            : null;
        if (_settings.ChartTarget == "both")
        {
            return stable ?? prerelease ??
                   FolderDetector.DetectFrom(_settings.LastRootPath);
        }

        var preferred = _settings.ChartTarget switch
        {
            "prerelease" => prerelease,
            _ => stable
        };
        if (preferred is not null)
        {
            return preferred;
        }

        return FolderDetector.DetectFrom(_settings.LastRootPath) ??
               FolderDetector.DetectFrom(_settings.LastExplicitOriginalPath);
    }

    private FolderInfo? ResolveSecondaryChartFolder(FolderInfo primary)
    {
        if (_settings.ChartTarget != "both")
        {
            return null;
        }

        var stable = StableGameRoot is { } stableRoot
            ? FolderDetector.DetectFrom(stableRoot)
            : null;
        var prerelease = PrereleaseGameRoot is { } preRoot
            ? FolderDetector.DetectFrom(preRoot)
            : null;
        return primary.RootPath.Equals(
                   stable?.RootPath,
                   StringComparison.OrdinalIgnoreCase)
            ? prerelease
            : stable;
    }

    // Sinmai 模式：下载不依赖 MajdataPlay，曲目先落到应用托管的暂存目录，
    // 曲库/去重/目录状态都照常工作，下载完成后再转换进 Sinmai。
    private bool IsSinmaiMode =>
        _settings.ChartTarget.Equals("sinmai", StringComparison.OrdinalIgnoreCase);

    private string SinmaiStagingRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MajdataSync",
        "sinmai-library",
        "Original");

    private FolderInfo? BuildSinmaiStagingFolder()
    {
        var root = SinmaiStagingRoot;
        Directory.CreateDirectory(root);
        var chartsRoot = Directory.GetParent(root)?.FullName ?? root;
        var folders = 0;
        var synced = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (Path.GetFileName(dir).StartsWith('.'))
                {
                    continue;
                }

                folders++;
                if (File.Exists(Path.Combine(dir, ".majdata-sync.json")) ||
                    File.Exists(Path.Combine(dir, "id")))
                {
                    synced++;
                }
            }
        }
        catch
        {
            // 统计仅用于展示。
        }

        return new FolderInfo
        {
            RootPath = root,
            ChartsRoot = chartsRoot,
            GameRoot = chartsRoot,
            DetectedAutomatically = false,
            ExistingChartFolders = folders,
            SyncedChartFolders = synced
        };
    }

    private async Task EnableAutoCheckAsync()
    {
        _settings.AutoCheck = true;
        SettingsStore.Save(_settings);
        await SendSettingsAsync();
        await SendAsync("autoCheckEnabled", new { autoCheck = true });
    }

    private async Task TestNetworkAsync()
    {
        await SendAsync("networkTesting", new { message = "正在并行测速站点与 DNS 节点…" });
        try
        {
            var routes = await _api.RefreshNetworkNodesAsync(CancellationToken.None);
            var available = routes.Where(route => route.Available).ToArray();
            await SendAsync("networkNode", new
            {
                routes = available.Select(route => new
                {
                    host = route.Host,
                    latencyMs = route.LatencyMs,
                    addresses = route.Addresses.Select(address => address.ToString()).ToArray()
                }).ToArray(),
                fastest = available.FirstOrDefault()?.Host ?? "",
                message = available.Length > 0
                    ? $"最快站点：{available[0].Host}，IP {available[0].Addresses.FirstOrDefault()}"
                    : "没有找到可用站点"
            });
        }
        catch (Exception ex)
        {
            await SendAsync("networkNode", new
            {
                routes = Array.Empty<object>(),
                fastest = "",
                message = "测速失败：" + ex.Message
            });
        }
    }

    private async Task TestOnlineSourcesAsync()
    {
        await SendAsync("onlineSourceTesting", new { message = "正在测试本站与镜像延迟…" });
        try
        {
            var routes = await _api.RefreshNetworkNodesAsync(CancellationToken.None);
            var sources = routes
                .Select(route => new
                {
                    host = route.Host,
                    url = MirrorSelector.ApiRoot(route.Host) + "/",
                    latencyMs = route.Available ? route.LatencyMs : (long?)null,
                    available = route.Available,
                    addresses = route.Addresses.Select(address => address.ToString()).ToArray()
                })
                .ToArray();
            await SendAsync("onlineSourceLatency", new
            {
                sources,
                fastest = sources
                    .Where(source => source.available)
                    .OrderBy(source => source.latencyMs)
                    .FirstOrDefault()?.host ?? "",
                testedAt = DateTimeOffset.Now
            });
        }
        catch (Exception ex)
        {
            await SendAsync("onlineSourceLatency", new
            {
                sources = Array.Empty<object>(),
                fastest = "",
                testedAt = DateTimeOffset.Now,
                error = ex.Message
            });
        }
    }

    private bool CurrentChannelIsPrerelease =>
        _settings.GameChannel.Equals("prerelease", StringComparison.OrdinalIgnoreCase);

    private bool IsCnbRoute =>
        _settings.GameDownloadRoute.Equals("cnb", StringComparison.OrdinalIgnoreCase);

    private string EffectiveGitHubRoute => IsCnbRoute ? "fast" : _settings.GameDownloadRoute;

    private string? StableGameRoot =>
        NormalizeConfiguredRoot(
            _settings.StableGameRootPath ??
            (_settings.GameChannel.Equals("stable", StringComparison.OrdinalIgnoreCase)
                ? _settings.GameRootPath
                : null));

    private string? PrereleaseGameRoot =>
        NormalizeConfiguredRoot(
            _settings.PrereleaseGameRootPath ??
            (_settings.GameChannel.Equals("prerelease", StringComparison.OrdinalIgnoreCase)
                ? _settings.GameRootPath
                : null));

    private string? CurrentGameRoot => CurrentChannelIsPrerelease
        ? PrereleaseGameRoot
        : StableGameRoot;

    private static string? NormalizeConfiguredRoot(string? root) =>
        !string.IsNullOrWhiteSpace(root) && Directory.Exists(root)
            ? NormalizeGameRoot(root)
            : null;

    private static string NormalizeGameRoot(string root)
    {
        var exe = Directory.Exists(root)
            ? Directory.GetFiles(root, "MajdataPlay.exe", SearchOption.TopDirectoryOnly).FirstOrDefault()
            : null;
        return exe is null ? root : Path.GetDirectoryName(exe)!;
    }

    private void StoreChannelRoot(bool prerelease, string root, bool activateChannel = true)
    {
        Directory.CreateDirectory(Path.Combine(root, "MaiCharts", "Original"));
        if (prerelease)
        {
            _settings.PrereleaseGameRootPath = root;
        }
        else
        {
            _settings.StableGameRootPath = root;
        }
        if (activateChannel)
        {
            _settings.GameRootPath = root;
            _settings.GameChannel = prerelease ? "prerelease" : "stable";
        }
        SettingsStore.Save(_settings);
        _folder = ResolveChartFolder();
    }

    private async Task ChooseGameFolderAsync()
    {
        var prerelease = _settings.ChartTarget == "prerelease";
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = prerelease ? "选择测试版游戏目录" : "选择稳定版游戏目录",
            Multiselect = false,
            InitialDirectory = CurrentGameRoot ?? Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        var selected = Path.GetFullPath(dialog.FolderName);
        var exe = Directory.GetFiles(selected, "MajdataPlay.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (exe is not null)
        {
            selected = Path.GetDirectoryName(exe)!;
        }

        StoreChannelRoot(prerelease, selected);
        await SendAsync("chartTarget", new
        {
            target = _settings.ChartTarget,
            folder = ResolveChartFolder()?.RootPath ?? "",
            stableRoot = StableGameRoot ?? "",
            prereleaseRoot = PrereleaseGameRoot ?? ""
        });
        var detectedFolder = FolderDetector.DetectFrom(selected);
        if (detectedFolder is not null)
        {
            _folder = detectedFolder;
            _settings.LastRootPath = detectedFolder.RootPath;
            SettingsStore.Save(_settings);
            await SendAsync("folder", FolderPayload(detectedFolder));
        }
        await SendGameStatusAsync();
        await SendAsync("toast", new
        {
            kind = "success",
            message = GameManager.IsInstalled(selected)
                ? "已选择游戏目录：" + selected
                : "已选择安装目录，可继续下载游戏"
        });
    }

    private async Task ChooseChannelFolderAsync(JsonElement payload)
    {
        var channel = GetString(payload, "channel");
        var prerelease = channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase);
        var initial = (prerelease ? PrereleaseGameRoot : StableGameRoot) ??
                      Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = prerelease ? "选择测试版游戏目录" : "选择稳定版游戏目录",
            Multiselect = false,
            InitialDirectory = initial
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        var selected = Path.GetFullPath(dialog.FolderName);
        var exe = Directory.GetFiles(selected, "MajdataPlay.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (exe is not null)
        {
            selected = Path.GetDirectoryName(exe)!;
        }

        StoreChannelRoot(prerelease, selected);
        await SendAsync("chartTarget", new
        {
            target = _settings.ChartTarget,
            folder = ResolveChartFolder()?.RootPath ?? "",
            stableRoot = StableGameRoot ?? "",
            prereleaseRoot = PrereleaseGameRoot ?? ""
        });
        await SendGameStatusAsync();
        await SendAsync("toast", new
        {
            kind = "success",
            message = (prerelease ? "测试版" : "稳定版") + "默认目录：" + selected
        });
    }

    private Task SaveGameSourceAsync(JsonElement payload)
    {
        var route = GetString(payload, "route");
        _settings.GameDownloadSource = "github";
        _settings.GameDownloadRoute = route is "proxy" or "mirror" or "direct" or "cnb" or "auto"
            ? route
            : "fast";
        SettingsStore.Save(_settings);
        return Task.CompletedTask;
    }

    private async Task SendGameStatusAsync()
    {
        var root = CurrentGameRoot;
        var prerelease = CurrentChannelIsPrerelease;
        await SendAsync("gameStatus", new
        {
            gameRoot = root ?? "",
            stableRoot = StableGameRoot ?? "",
            prereleaseRoot = PrereleaseGameRoot ?? "",
            installed = root is not null && GameManager.IsInstalled(root),
            stableInstalled = StableGameRoot is { } stable && GameManager.IsInstalled(stable),
            prereleaseInstalled = PrereleaseGameRoot is { } pre && GameManager.IsInstalled(pre),
            source = _settings.GameDownloadSource,
            downloadRoute = _settings.GameDownloadRoute,
            channel = prerelease ? "prerelease" : "stable",
            nightlyAvailable = root is not null && GameManager.HasNightlyUpdate(root),
            skins = root is null ? new List<SkinItem>() : GameManager.GetInstalledSkins(root)
        });
    }

    private async Task SwitchGameChannelAsync(JsonElement payload)
    {
        if (_operationRunning)
        {
            return;
        }

        var request = payload.Deserialize<GameChannelRequest>(JsonOptions.Default);
        var prerelease = request?.Channel?.Equals("prerelease", StringComparison.OrdinalIgnoreCase) == true;
        var targetRoot = prerelease ? PrereleaseGameRoot : StableGameRoot;
        if (targetRoot is null)
        {
            await SendAsync("toast", new
            {
                kind = "warning",
                message = $"请先选择{(prerelease ? "测试版" : "稳定版")}的游戏目录"
            });
            return;
        }

        if (CurrentChannelIsPrerelease == prerelease &&
            GameManager.IsInstalled(targetRoot))
        {
            return;
        }

        if (!GameManager.IsInstalled(targetRoot))
        {
            await SendAsync("toast", new
            {
                kind = "warning",
                message = $"{(prerelease ? "测试版" : "稳定版")}目录中尚未检测到游戏，请在该版本目录首次下载完整包"
            });
            await SendGameStatusAsync();
            return;
        }

        BeginOperation();
        try
        {
            await SendAsync("operation", new
            {
                stage = "download",
                message = prerelease
                    ? "测试版目录已存在，正在切换…"
                    : "稳定版目录已存在，正在切回…",
                indeterminate = true
            });
            _settings.GameChannel = prerelease ? "prerelease" : "stable";
            _settings.GameRootPath = targetRoot;
            SettingsStore.Save(_settings);
            await SendAsync("operation", new
            {
                stage = "done",
                message = prerelease ? "已切换到测试版" : "已切换到稳定版"
            });
            await SendGameStatusAsync();
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "版本切换失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task InstallGameAsync(JsonElement payload)
    {
        if (_operationRunning)
        {
            return;
        }

        var requestedChannel = GetString(payload, "channel");
        var prerelease = requestedChannel.Equals("prerelease", StringComparison.OrdinalIgnoreCase) ||
                         (string.IsNullOrWhiteSpace(requestedChannel) &&
                          _settings.GameChannel.Equals("prerelease", StringComparison.OrdinalIgnoreCase));
        var target = prerelease ? PrereleaseGameRoot : StableGameRoot;
        if (target is null)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = prerelease ? "选择测试版安装目录" : "选择稳定版安装目录",
                Multiselect = false,
                InitialDirectory = CurrentGameRoot ?? Environment.GetFolderPath(
                    Environment.SpecialFolder.DesktopDirectory)
            };
            if (dialog.ShowDialog(_window) != true)
            {
                return;
            }

            var selected = Path.GetFullPath(dialog.FolderName);
            var gameAlreadyExists = Directory.GetFiles(
                selected,
                "MajdataPlay.exe",
                SearchOption.TopDirectoryOnly).Length > 0;
            var isGameFolder = string.Equals(
                Path.GetFileName(Path.TrimEndingDirectorySeparator(selected)),
                "MajdataPlay",
                StringComparison.OrdinalIgnoreCase);
            target = gameAlreadyExists || isGameFolder
                ? selected
                : Path.Combine(selected, "MajdataPlay");
        }

        StoreChannelRoot(prerelease, target, activateChannel: false);
        BeginOperation();
        try
        {
            var status = new Progress<(string Message, double? Progress)>(value =>
                _ = SendAsync("operation", new
                {
                    stage = "download",
                    message = value.Message,
                    progress = value.Progress
                }));
            await _game.InstallGameAsync(
                target,
                prerelease,
                prerelease ? "fast" : "cnb-stable",
                status,
                _operation!.Token);
            var detected = FolderDetector.DetectFrom(target);
            if (detected is not null)
            {
                _folder = detected;
                _settings.LastRootPath = detected.RootPath;
                SettingsStore.Save(_settings);
                await SendAsync("folder", FolderPayload(detected));
            }
            StoreChannelRoot(prerelease, target);
            await SendAsync("operation", new { stage = "done", message = "游戏安装完成" });
            await SendGameStatusAsync();
            await SendAsync("toast", new
            {
                kind = "success",
                message = "MajdataPlay 已安装到 " + target
            });
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已取消安装" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "安装失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task CheckGameUpdateAsync()
    {
        var root = CurrentGameRoot;
        if (root is null || !GameManager.IsInstalled(root))
        {
            await SendAsync("toast", new { kind = "warning", message = "请先安装或选择游戏目录" });
            return;
        }

        BeginOperation();
        try
        {
            _pendingGameUpdates = (await _game.CheckGameUpdateAsync(
                root,
                !GameManager.IsPrerelease(root) && IsCnbRoute,
                _operation!.Token)).Files;
            await SendAsync("gameUpdates", new
            {
                count = _pendingGameUpdates.Count,
                files = _pendingGameUpdates.Take(30).Select(item => item.FilePath).ToArray()
            });
            await SendAsync("operation", new
            {
                stage = "done",
                message = _pendingGameUpdates.Count == 0
                    ? "游戏已是最新版本"
                    : $"发现 {_pendingGameUpdates.Count} 个文件需要更新"
            });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task UpdateGameAsync()
    {
        var root = CurrentGameRoot;
        if (root is null || _operationRunning)
        {
            return;
        }

        BeginOperation();
        try
        {
            var prerelease = GameManager.IsPrerelease(root);
            var updates = _pendingGameUpdates.Count > 0
                ? _pendingGameUpdates
                : (await _game.CheckGameUpdateAsync(
                    root,
                    !prerelease && IsCnbRoute,
                    _operation!.Token)).Files;
            if (updates.Count == 0)
            {
                await SendAsync("operation", new { stage = "done", message = "游戏已是最新版本" });
                await SendAsync("gameUpdates", new { count = 0, files = Array.Empty<string>() });
                return;
            }

            await SendAsync("operation", new
            {
                stage = "download",
                message = prerelease
                    ? "正在下载测试版 nightly 完整包，曲目、皮肤、缓存和设置将保留…"
                    : "正在下载稳定版完整包，曲目、皮肤、缓存和设置将保留…",
                indeterminate = true
            });
            var status = new Progress<(string Message, double? Progress)>(value =>
                _ = SendAsync("operation", new
                {
                    stage = "download",
                    message = value.Message,
                    progress = value.Progress,
                    indeterminate = value.Progress is null
                }));
            await _game.SwitchChannelAsync(
                root,
                prerelease,
                prerelease ? "fast" : "cnb-stable",
                status,
                _operation!.Token);
            var remaining = (await _game.CheckGameUpdateAsync(
                root,
                !prerelease && IsCnbRoute,
                _operation!.Token)).Files;
            _pendingGameUpdates = remaining;
            await SendAsync("gameUpdates", new
            {
                count = remaining.Count,
                files = remaining.Take(30).Select(item => item.FilePath).ToArray()
            });
            await SendAsync("operation", new
            {
                stage = "done",
                message = remaining.Count == 0
                    ? "游戏更新完成，完整包已解压并清理"
                    : $"更新包已安装，但仍有 {remaining.Count:N0} 个文件需要检查"
            });
            await SendGameStatusAsync();
            await SendAsync("toast", new
            {
                kind = remaining.Count == 0 ? "success" : "warning",
                message = remaining.Count == 0
                    ? "MajdataPlay 已更新到最新版本"
                    : $"还有 {remaining.Count:N0} 个文件需要继续更新"
            });
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已取消游戏更新" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new
            {
                kind = "error",
                message = "游戏更新中断：" + ex.Message
            });
        }
        finally
        {
            EndOperation();
        }
    }

    private void LaunchGame(JsonElement payload)
    {
        var root = CurrentGameRoot;
        if (root is null)
        {
            _ = SendAsync("toast", new { kind = "warning", message = "请先设置游戏目录" });
            return;
        }

        try
        {
            GameManager.LaunchGame(root, GetString(payload, "option"));
            _ = SendAsync("toast", new { kind = "success", message = "游戏已启动" });
        }
        catch (Exception ex)
        {
            _ = SendAsync("toast", new { kind = "error", message = "启动失败：" + ex.Message });
        }
    }

    private void OpenGameFolder()
    {
        var root = CurrentGameRoot;
        if (root is not null && Directory.Exists(root))
        {
            OpenFolderPath(root);
        }
    }

    private void OpenGameFolder(JsonElement payload)
    {
        var channel = GetString(payload, "channel");
        if (channel.Length == 0)
        {
            OpenGameFolder();
            return;
        }

        var root = channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase)
            ? PrereleaseGameRoot
            : StableGameRoot;
        if (root is null || !Directory.Exists(root))
        {
            _ = SendAsync("toast", new
            {
                kind = "warning",
                message = "还没有设置" + (channel.Equals("prerelease", StringComparison.OrdinalIgnoreCase)
                    ? "测试版"
                    : "稳定版") + "目录"
            });
            return;
        }
        OpenFolderPath(root);
    }

    private static void OpenFolderPath(string path)
    {
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
            {
                UseShellExecute = true
            });
        }
    }

    private async Task LoadSkinsAsync()
    {
        var root = CurrentGameRoot;
        if (root is null)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先选择游戏目录" });
            return;
        }

        try
        {
            var skins = await GameManager.GetSkinsAsync(
                root,
                _settings.GameDownloadSource != "github",
                null,
                CancellationToken.None);
            await SendAsync("skins", new { online = skins, installed = GameManager.GetInstalledSkins(root) });
        }
        catch (Exception ex)
        {
            await SendAsync("toast", new { kind = "error", message = "读取皮肤列表失败：" + ex.Message });
        }
    }

    private async Task InstallSkinAsync(JsonElement payload)
    {
        var root = CurrentGameRoot;
        if (root is null || _operationRunning)
        {
            return;
        }

        var request = payload.Deserialize<SkinInstallRequest>(JsonOptions.Default);
        if (request is null || string.IsNullOrWhiteSpace(request.FileName))
        {
            return;
        }

        BeginOperation();
        try
        {
            var status = new Progress<string>(message => _ = SendAsync("operation", new
            {
                stage = "import",
                message,
                indeterminate = true
            }));
            await _game.InstallSkinAsync(
                root,
                new SkinItem
                {
                    Name = request.Name ?? Path.GetFileNameWithoutExtension(request.FileName),
                    FileName = request.FileName,
                    Size = request.Size
                },
                _settings.GameDownloadSource != "github",
                status,
                _operation!.Token);
            await SendAsync("operation", new { stage = "done", message = "皮肤安装完成" });
            await LoadSkinsAsync();
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "皮肤安装失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task LoadGameSettingsAsync()
    {
        var root = CurrentGameRoot;
        if (root is null)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先选择游戏目录" });
            return;
        }

        try
        {
            await SendAsync("gameSettings", GameManager.LoadGameSettings(root));
        }
        catch (Exception ex)
        {
            await SendAsync("toast", new { kind = "warning", message = ex.Message });
        }
    }

    private async Task ApplySkinAsync(JsonElement payload)
    {
        var root = CurrentGameRoot;
        if (root is null)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先选择游戏目录" });
            return;
        }

        var request = payload.Deserialize<SkinApplyRequest>(JsonOptions.Default);
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return;
        }

        try
        {
            var active = GameManager.ApplySkin(root, request.Name);
            await SendAsync("toast", new { kind = "success", message = "已应用皮肤：" + active });
            await SendGameStatusAsync();
            await LoadGameSettingsAsync();
            await LoadSkinsAsync();
        }
        catch (Exception ex)
        {
            await SendAsync("toast", new { kind = "error", message = "应用皮肤失败：" + ex.Message });
        }
    }

    private async Task SaveGameSettingsAsync(JsonElement payload)
    {
        var root = CurrentGameRoot;
        if (root is null)
        {
            return;
        }

        try
        {
            if (payload.TryGetProperty("settings", out var settings))
            {
                GameManager.SaveGameSettings(root, settings);
                await SendAsync("toast", new { kind = "success", message = "游戏设置已保存" });
                await LoadGameSettingsAsync();
            }
        }
        catch (Exception ex)
        {
            await SendAsync("toast", new { kind = "error", message = "保存设置失败：" + ex.Message });
        }
    }

    private async Task MeasureNetworkInBackgroundAsync()
    {
        await SendAsync("networkTesting", new { message = "正在测试站点与 DNS 节点…" });
        try
        {
            var routes = await _api.EnsureNetworkRoutesAsync(CancellationToken.None);
            var available = routes.Where(route => route.Available).ToArray();
            await SendAsync("networkNode", new
            {
                routes = available.Select(route => new
                {
                    host = route.Host,
                    latencyMs = route.LatencyMs,
                    addresses = route.Addresses.Select(address => address.ToString()).ToArray()
                }).ToArray(),
                fastest = available.FirstOrDefault()?.Host ?? "",
                message = available.Length > 0
                    ? $"启动测速完成，最快站点 {available[0].Host}（{available[0].LatencyMs} ms）"
                    : "启动测速完成，暂无可用站点"
            });
        }
        catch (Exception ex)
        {
            await SendAsync("networkNode", new
            {
                routes = Array.Empty<object>(),
                fastest = "",
                message = "启动测速失败：" + ex.Message
            });
        }
    }

    private async Task LoadIndexAsync(bool useCache)
    {
        if (!EnsureReady() || _operationRunning)
        {
            return;
        }

        var cachePath = CatalogCachePath;

        if (File.Exists(cachePath))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<List<ChartItem>>(
                    await File.ReadAllTextAsync(cachePath),
                    JsonOptions.Default);
                if (cached is { Count: > 0 })
                {
                    _charts = cached;
                    _lastIndexAt = File.GetLastWriteTime(cachePath);
                    await PublishCatalogAsync();
                    if (useCache)
                    {
                        _ = RefreshCatalogInBackgroundAsync(cachePath, knownCount: cached.Count);
                        return;
                    }
                }
            }
            catch
            {
                // A corrupt cache is replaced by a complete index.
            }
        }

        BeginOperation();
        try
        {
            var status = new Progress<string>(message => _ = SendAsync("catalogBackground", new
            {
                running = true,
                message
            }));
            _charts = await _api.GetAllChartsAsync(status, _operation!.Token);
            if (_charts.Count == 0)
            {
                throw new InvalidDataException(
                    "没有读取到完整曲目索引" +
                    (string.IsNullOrWhiteSpace(_api.LastIndexError) ? "" : "：" + _api.LastIndexError));
            }
            _lastIndexAt = DateTimeOffset.Now;
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllTextAsync(
                cachePath,
                JsonSerializer.Serialize(_charts, JsonOptions.Compact),
                _operation.Token);
            CatalogCacheStore.Save(cachePath, _charts);
            await PublishCatalogAsync();
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = $"索引完成，共 {_charts.Count:N0} 首曲目"
            });
        }
        catch (OperationCanceledException)
        {
            await SendAsync("catalogBackground", new { running = false, message = "索引已停止" });
        }
        catch (Exception ex)
        {
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = "读取索引失败：" + ex.Message
            });
            await SendAsync("toast", new
            {
                kind = "error",
                message = "读取索引失败：" + ex.Message
            });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ReloadIndexInBackgroundAsync()
    {
        if (!EnsureReady() || _catalogRefreshRunning)
        {
            return;
        }
        _catalogRefreshRunning = true;
        await SendAsync("catalogBackground", new
        {
            running = true,
            message = "正在刷新曲目索引…"
        });
        try
        {
            var refreshed = await _api.GetAllChartsAsync(new Progress<string>(_ => { }), CancellationToken.None);
            if (refreshed.Count == 0)
            {
                await SendAsync("catalogBackground", new
                {
                    running = false,
                    message = string.IsNullOrWhiteSpace(_api.LastIndexError)
                        ? "索引刷新未取得结果"
                        : _api.LastIndexError
                });
                return;
            }
            _charts = refreshed;
            _lastIndexAt = DateTimeOffset.Now;
            await File.WriteAllTextAsync(
                CatalogCachePath,
                JsonSerializer.Serialize(_charts, JsonOptions.Compact));
            CatalogCacheStore.Save(CatalogCachePath, _charts);
            await PublishCatalogAsync();
            await SendAsync("catalogUpdated", new { total = _charts.Count, indexedAt = _lastIndexAt });
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = $"索引刷新完成 · {_charts.Count:N0} 首"
            });
            await SendAsync("toast", new
            {
                kind = "success",
                message = $"索引已刷新，共 {_charts.Count:N0} 首曲目"
            });
        }
        catch (Exception ex)
        {
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = "索引刷新失败：" + ex.Message
            });
            await SendAsync("toast", new { kind = "error", message = "读取索引失败：" + ex.Message });
        }
        finally
        {
            _catalogRefreshRunning = false;
        }
    }

    private static string CatalogCachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MajdataSync",
        "catalog.json");

    private async Task<bool> LoadCachedCatalogAsync()
    {
        var cachePath = CatalogCachePath;
        if (!File.Exists(cachePath))
        {
            await SendAsync("catalogLoading", new
            {
                message = "正在建立完整曲目索引…"
            });
            return false;
        }

        try
        {
            var cached = JsonSerializer.Deserialize<List<ChartItem>>(
                await File.ReadAllTextAsync(cachePath),
                JsonOptions.Default);
            if (cached is not { Count: > 0 })
            {
                return false;
            }

            _charts = cached;
            _lastIndexAt = File.GetLastWriteTime(cachePath);
            await PublishCatalogAsync();
            return true;
        }
        catch
        {
            await SendAsync("catalogLoading", new
            {
                message = "缓存无法读取，正在重新建立索引…"
            });
            return false;
        }
    }

    private async Task InitializeCatalogInBackgroundAsync()
    {
        if (_catalogRefreshRunning)
        {
            return;
        }

        _catalogRefreshRunning = true;
        try
        {
            if (_charts.Count > 0)
            {
                await RefreshCatalogInBackgroundAsync(CatalogCachePath, _charts.Count);
                return;
            }

            await LoadIndexAsync(useCache: true);
        }
        finally
        {
            _catalogRefreshRunning = false;
        }
    }

    private async Task ResetCatalogStateAsync()
    {
        _charts = [];
        _catalogSummary = null;
        _lastIndexAt = null;
        await PublishCatalogAsync();
    }

    private async Task LoadCatalogAfterFolderChangeAsync()
    {
        if (_catalogRefreshRunning)
        {
            return;
        }

        _catalogRefreshRunning = true;
        try
        {
            if (!await LoadCachedCatalogAsync())
            {
                await LoadIndexAsync(useCache: true);
            }
            else
            {
                _ = RefreshCatalogInBackgroundAsync(CatalogCachePath, _charts.Count);
            }
        }
        finally
        {
            _catalogRefreshRunning = false;
        }
    }

    private async Task RefreshCatalogInBackgroundAsync(string cachePath, int knownCount)
    {
        using var refreshCancellation = new CancellationTokenSource();
        try
        {
            var refreshed = await _api.GetAllChartsAsync(
                new Progress<string>(_ => { }),
                refreshCancellation.Token);
            if (refreshed.Count == 0)
            {
                return;
            }

            var previous = CatalogCacheStore.Load(cachePath);
            var changed = refreshed.Any(chart =>
                !previous.Charts.TryGetValue(chart.Id, out var hash) ||
                !string.Equals(hash, chart.Hash, StringComparison.Ordinal));
            var countChanged = refreshed.Count != knownCount;
            if (!changed && !countChanged)
            {
                _lastIndexAt = DateTimeOffset.Now;
                await SendAsync("catalogBackground", new
                {
                    running = false,
                    message = "索引已是最新"
                });
                return;
            }

            await SendAsync("catalogBackground", new
            {
                running = true,
                message = $"正在后台校验索引 · 当前可用 {knownCount:N0} 首"
            });

            _charts = refreshed;
            _lastIndexAt = DateTimeOffset.Now;
            await File.WriteAllTextAsync(
                cachePath,
                JsonSerializer.Serialize(_charts, JsonOptions.Compact),
                refreshCancellation.Token);
            CatalogCacheStore.Save(cachePath, _charts);
            await PublishCatalogAsync();
            await SendAsync("catalogUpdated", new { total = _charts.Count, indexedAt = _lastIndexAt });
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = $"后台索引已更新 · {_charts.Count:N0} 首"
            });
        }
        catch
        {
            // The cached catalog remains usable if a refresh fails.
            await SendAsync("catalogBackground", new
            {
                running = false,
                message = "后台索引校验未完成，继续使用本地缓存"
            });
        }
    }

    private async Task RunSyncAsync(JsonElement payload)
    {
        if (!EnsureReady() || _operationRunning || _folder is null)
        {
            return;
        }

        var request = payload.Deserialize<SyncRequest>(JsonOptions.Default) ?? new SyncRequest();
        request.ChartIds ??= [];
        request.IncludeVideo = GetBool(payload, "includeVideo", _settings.IncludeVideo);
        request.Concurrency = Math.Clamp(request.Concurrency, 1, 12);
        request.StorageTarget = ResolveStorageTarget(
            GetString(payload, "storageTarget") is { Length: > 0 } requestedTarget
                ? requestedTarget
                : _settings.StorageTarget);
        BeginOperation();
        try
        {
            if (_charts.Count == 0)
            {
                var status = new Progress<string>(message => _ = SendAsync("operation", new
                {
                    stage = "index",
                    message,
                    indeterminate = true
                }));
                _charts = await _api.GetAllChartsAsync(status, _operation!.Token);
                _lastIndexAt = DateTimeOffset.Now;
                await PublishCatalogAsync();
            }

            var store = new InventoryStore(_folder.RootPath);
            var inventory = await store.LoadAsync(_operation!.Token);
            var selected = SelectCharts(_charts, inventory, request);
            if (request.Limit is > 0)
            {
                selected = selected.Take(request.Limit.Value).ToList();
            }

            if (selected.Count == 0)
            {
                await SendAsync("operation", new
                {
                    stage = "done",
                    message = request.UpdatedOnly ? "当前没有需要同步的新谱面" : "筛选结果为空"
                });
                await SendAsync("toast", new
                {
                    kind = "info",
                    message = request.UpdatedOnly ? "已是最新" : "没有符合条件的曲目"
                });
                return;
            }

            await SendAsync("operation", new
            {
                stage = "download",
                message = $"准备下载 {selected.Count:N0} 首曲目",
                total = selected.Count,
                completed = 0
            });

            var installer = new ChartInstaller(_api);
            var secondaryFolder = _settings.ChartTarget == "both"
                ? ResolveSecondaryChartFolder(_folder)
                : null;
            var secondaryStore = secondaryFolder is null
                ? null
                : new InventoryStore(secondaryFolder.RootPath);
            var secondaryInventory = secondaryStore is null
                ? null
                : await secondaryStore.LoadAsync(_operation!.Token);
            var secondaryLock = new SemaphoreSlim(1, 1);
            var successful = 0;
            var failed = 0;
            var skipped = 0;
            var completed = 0;
            var semaphore = new SemaphoreSlim(request.Concurrency);
            var inventoryLock = new SemaphoreSlim(1, 1);
            var tasks = selected.Select(async chart =>
            {
                await semaphore.WaitAsync(_operation.Token);
                try
                {
                    var prior = inventory.Charts.GetValueOrDefault(chart.Id);
                    var cacheFolder = OnlineCacheWriter.CacheFolder(_folder, chart.Hash);
                    var cacheReady = Directory.Exists(cacheFolder) &&
                                     File.Exists(Path.Combine(cacheFolder, "maidata.txt")) &&
                                     File.Exists(Path.Combine(cacheFolder, "track.mp3")) &&
                                     File.Exists(Path.Combine(cacheFolder, "bg.jpg"));
                    if (prior is not null &&
                        string.Equals(prior.Hash, chart.Hash, StringComparison.Ordinal) &&
                        Directory.Exists(Path.Combine(_folder.RootPath, prior.Folder)) &&
                        (request.StorageTarget == "local" || cacheReady))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }

                    await SendAsync("task", new
                    {
                        id = chart.Id,
                        state = "downloading",
                        title = chart.Title,
                        subtitle = "正在下载曲目资源"
                    });
                    var record = await installer.DownloadChartAsync(
                        _folder,
                        chart,
                        request.IncludeVideo,
                        Math.Min(request.Concurrency, 4),
                        async (label, fraction) =>
                        {
                            await SendAsync("task", new
                            {
                                id = chart.Id,
                                state = "downloading",
                                title = chart.Title,
                                subtitle = label,
                                progress = fraction
                            });
                        },
                        _operation.Token);
                    if (record is null)
                    {
                        return;
                    }

                    // Sinmai 模式下暂存目录就是目标，不写 MajdataPlay 在线缓存。
                    if (!IsSinmaiMode && _folder is not null && request.StorageTarget is "both" or "cache")
                    {
                        await SendAsync("task", new
                        {
                            id = chart.Id,
                            state = "downloading",
                            title = chart.Title,
                            subtitle = "正在写入 MajdataPlay 在线缓存",
                            progress = 1.0
                        });
                        await OnlineCacheWriter.PublishAsync(
                            _folder,
                            chart,
                            Path.Combine(_folder.RootPath, record.Folder),
                            _operation.Token);
                    }

                    if (!IsSinmaiMode && _folder is not null && request.StorageTarget == "cache")
                    {
                        Directory.Delete(Path.Combine(_folder.RootPath, record.Folder), recursive: true);
                        record.Folder = Path.GetRelativePath(
                            _folder.RootPath,
                            OnlineCacheWriter.CacheFolder(_folder, chart.Hash));
                    }

                    if (!IsSinmaiMode &&
                        secondaryFolder is not null &&
                        secondaryInventory is not null &&
                        secondaryStore is not null)
                    {
                        await SendAsync("task", new
                        {
                            id = chart.Id,
                            state = "downloading",
                            title = chart.Title,
                            subtitle = "正在同步到另一个游戏版本",
                            progress = 1.0
                        });
                        var primaryFolder = _folder;
                        var sourceFolder = primaryFolder is null
                            ? ""
                            : request.StorageTarget == "cache"
                                ? OnlineCacheWriter.CacheFolder(primaryFolder, chart.Hash)
                                : Path.Combine(primaryFolder.RootPath, record.Folder);
                        if (Directory.Exists(sourceFolder))
                        {
                            var secondaryRecord = await OnlineCacheWriter.CopyToFolderAsync(
                                secondaryFolder,
                                chart,
                                sourceFolder,
                                _operation.Token);
                            await secondaryLock.WaitAsync(_operation.Token);
                            try
                            {
                                secondaryInventory.Charts[chart.Id] = secondaryRecord;
                                secondaryInventory.LastSyncAt = DateTimeOffset.Now;
                                await secondaryStore.SaveAsync(
                                    secondaryInventory,
                                    _operation.Token);
                            }
                            finally
                            {
                                secondaryLock.Release();
                            }
                        }
                    }

                    await inventoryLock.WaitAsync(_operation.Token);
                    try
                    {
                        inventory.Charts[chart.Id] = record;
                        inventory.LastSyncAt = DateTimeOffset.Now;
                        try
                        {
                            await store.SaveAsync(inventory, _operation.Token);
                        }
                        catch (OperationCanceledException) when (_operation.IsCancellationRequested)
                        {
                            await store.SaveAsync(inventory, CancellationToken.None);
                        }
                    }
                    finally
                    {
                        inventoryLock.Release();
                    }

                    if (IsSinmaiMode)
                    {
                        await ConvertOneToSinmaiAsync(
                            chart,
                            Path.Combine(_folder.RootPath, record.Folder),
                            subtitle => SendAsync("task", new
                            {
                                id = chart.Id,
                                state = "downloading",
                                title = chart.Title,
                                subtitle,
                                progress = 1.0
                            }),
                            _operation.Token);
                    }

                    Interlocked.Increment(ref successful);
                    await SendAsync("task", new
                    {
                        id = chart.Id,
                        state = "done",
                        title = chart.Title,
                        subtitle = IsSinmaiMode ? "已转换到 Sinmai 新曲栏目" : "已写入 " + record.Folder,
                        progress = 1.0
                    });
                    await SendAsync("chartUpdated", new { id = chart.Id, downloaded = true });
                }
                catch (OperationCanceledException)
                {
                    // Cached resources remain available for retry.
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    await SendAsync("task", new
                    {
                        id = chart.Id,
                        state = "error",
                        title = chart.Title,
                        subtitle = ex.Message
                    });
                }
                finally
                {
                    var processed = Interlocked.Increment(ref completed);
                    await SendAsync("operation", new
                    {
                        stage = "download",
                        message = $"正在处理：{chart.Title}",
                        completed = processed,
                        total = selected.Count,
                        succeeded = successful,
                        failed,
                        skipped
                    });
                    semaphore.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);
            inventory.LastSyncAt = DateTimeOffset.Now;
            await store.SaveAsync(inventory, CancellationToken.None);
            var verb = IsSinmaiMode ? "转换到 Sinmai" : "下载";
            await SendAsync("operation", new
            {
                stage = "done",
                message = $"{verb}完成：成功 {successful}，跳过 {skipped}，失败 {failed}",
                completed = selected.Count,
                total = selected.Count,
                succeeded = successful,
                failed,
                skipped
            });
            await SendAsync("toast", new
            {
                kind = failed == 0 ? "success" : "warning",
                message = failed == 0
                    ? (IsSinmaiMode
                        ? $"已完成 {successful} 首曲目转换到 Sinmai 新曲栏目"
                        : $"已完成 {successful} 首曲目的下载")
                    : $"完成 {successful} 首，{failed} 首失败"
            });
            await RefreshDashboardAsync();
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已停止下载" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "同步失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private List<ChartItem> SelectCharts(
        IEnumerable<ChartItem> charts,
        SyncInventory inventory,
        SyncRequest request)
    {
        var query = charts.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(request.ChartId))
        {
            query = query.Where(chart =>
                chart.Id.Equals(request.ChartId, StringComparison.OrdinalIgnoreCase));
        }

        if (request.ChartIds.Count > 0)
        {
            var selectedIds = new HashSet<string>(
                request.ChartIds.Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            query = query.Where(chart => selectedIds.Contains(chart.Id));
        }

        if (request.UpdatedOnly)
        {
            query = query.Where(chart =>
            {
                if (!inventory.Charts.TryGetValue(chart.Id, out var record))
                {
                    return true;
                }

                return !string.Equals(record.Hash, chart.Hash, StringComparison.Ordinal) ||
                       !Directory.Exists(Path.Combine(_folder!.RootPath, record.Folder));
            });
        }

        if (TryParseDate(request.DateFrom, out var from))
        {
            query = query.Where(chart => chart.Timestamp.ToLocalTime().Date >= from.Date);
        }

        if (TryParseDate(request.DateTo, out var to))
        {
            query = query.Where(chart => chart.Timestamp.ToLocalTime().Date <= to.Date);
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim();
            query = query.Where(chart =>
                chart.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                chart.Artist.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                chart.Uploader.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                chart.Designer.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }

        query = query.Where(chart => chart.HasDifficulty(request.Difficulty ?? "all", request.Level));

        return query.OrderByDescending(chart => chart.Timestamp).ToList();
    }

    private async Task ImportZipAsync(JsonElement payload)
    {
        if (!EnsureReady())
        {
            return;
        }

        var request = payload.Deserialize<ImportZipRequest>(JsonOptions.Default);
        var zipPath = request?.ZipPath;
        if (string.IsNullOrWhiteSpace(zipPath))
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择要导入的 Majdata 谱面压缩包",
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(_window) != true)
            {
                return;
            }

            zipPath = dialog.FileName;
        }

        if (_operationRunning || _folder is null)
        {
            return;
        }

        BeginOperation();
        try
        {
            await SendAsync("operation", new
            {
                stage = "import",
                message = "正在导入 " + Path.GetFileName(zipPath),
                indeterminate = true
            });
            var installer = new ChartInstaller(_api);
            var status = new Progress<string>(message => _ = SendAsync("operation", new
            {
                stage = "import",
                message,
                indeterminate = true
            }));
            var record = await installer.ImportZipAsync(
                _folder,
                zipPath,
                status,
                _operation!.Token);
            await SendAsync("operation", new
            {
                stage = "done",
                message = $"已导入：{record.Folder}"
            });
            await SendAsync("toast", new
            {
                kind = "success",
                message = "ZIP 已解压到 Original\\" + record.Folder
            });
            await RefreshDashboardAsync();
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已取消导入" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "导入失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task SelectZipAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入的 Majdata 谱面压缩包",
            Filter = "ZIP 压缩包 (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(_window) == true)
        {
            await SendAsync("zipPicked", new { path = dialog.FileName });
        }
    }

    private SinmaiSettings BuildSinmaiSettings() => new()
    {
        GameRoot = _settings.SinmaiGameRoot,
        AssetDir = _settings.SinmaiAssetDir,
        VersionId = _settings.SinmaiVersionId,
        VersionName = _settings.SinmaiVersionName,
        GenreId = _settings.SinmaiGenreId,
        MusicVersion = _settings.SinmaiMusicVersion,
        ConvertVideo = _settings.SinmaiConvertVideo,
        EnableLocalJacket = _settings.SinmaiEnableLocalJacket
    };

    private async Task SendSinmaiStatusAsync()
    {
        var root = _settings.SinmaiGameRoot;
        var detected = root is not null && SinmaiDetector.IsGameRoot(root);
        await SendAsync("sinmaiStatus", new SinmaiStatus
        {
            Detected = detected,
            GameRoot = detected ? root : null,
            StreamingAssets = detected ? SinmaiDetector.StreamingAssets(root!) : null,
            Error = root is not null && !detected ? "目录中没有找到 Sinmai_Data/StreamingAssets" : null,
            AssetDir = _settings.SinmaiAssetDir,
            VersionId = _settings.SinmaiVersionId,
            VersionName = _settings.SinmaiVersionName,
            AquaMaiInstalled = detected && SinmaiDetector.HasAquaMai(root!),
            InstalledCount = _settings.SinmaiInstalled.Count
        });
    }

    private async Task ChooseSinmaiFolderAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择 Sinmai 的 Package 文件夹",
            Multiselect = false,
            InitialDirectory = _settings.SinmaiGameRoot ??
                               Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(_window) != true)
        {
            return;
        }

        var root = SinmaiDetector.Normalize(dialog.FolderName);
        if (root is null)
        {
            await SendAsync("toast", new
            {
                kind = "error",
                message = "没有识别到 Sinmai 目录。请选中包含 Sinmai.exe 的 Package 文件夹。"
            });
            return;
        }

        _settings.SinmaiGameRoot = root;
        SettingsStore.Save(_settings);
        await SendSinmaiStatusAsync();
        await SendAsync("toast", new { kind = "success", message = "已选择 Sinmai 目录：" + root });
    }

    private async Task DetectSinmaiFolderAsync()
    {
        var hint = _settings.SinmaiGameRoot ??
                   _settings.LastRootPath ??
                   Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var root = SinmaiDetector.DetectNearby(hint);
        if (root is null)
        {
            await SendAsync("toast", new
            {
                kind = "warning",
                message = "没有自动找到 Sinmai，请手动选择游戏目录。"
            });
            return;
        }

        _settings.SinmaiGameRoot = root;
        SettingsStore.Save(_settings);
        await SendSinmaiStatusAsync();
        await SendAsync("toast", new { kind = "success", message = "已识别 Sinmai 目录：" + root });
    }

    private async Task SaveSinmaiSettingsAsync(JsonElement payload)
    {
        var assetDir = GetString(payload, "assetDir");
        if (assetDir.Length > 0)
        {
            _settings.SinmaiAssetDir = assetDir.Trim().ToUpperInvariant();
        }

        var versionId = GetInt(payload, "versionId", _settings.SinmaiVersionId);
        if (versionId > 0)
        {
            _settings.SinmaiVersionId = versionId;
        }

        var versionName = GetString(payload, "versionName");
        if (versionName.Length > 0)
        {
            _settings.SinmaiVersionName = versionName;
        }

        var genreId = GetInt(payload, "genreId", _settings.SinmaiGenreId);
        if (genreId > 0)
        {
            _settings.SinmaiGenreId = genreId;
        }

        _settings.SinmaiConvertVideo = GetBool(payload, "convertVideo", _settings.SinmaiConvertVideo);
        _settings.SinmaiEnableLocalJacket = GetBool(payload, "enableLocalJacket", _settings.SinmaiEnableLocalJacket);
        SettingsStore.Save(_settings);
        await SendSinmaiStatusAsync();
    }

    private string AcbTemplatePath()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "acb-template.acb");
        return File.Exists(beside) ? beside : Path.Combine(AppContext.BaseDirectory, "libs", "acb-template.acb");
    }

    private async Task ConvertToSinmaiAsync(JsonElement payload)
    {
        if (!EnsureReady() || _folder is null || _operationRunning)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.SinmaiGameRoot) ||
            !SinmaiDetector.IsGameRoot(_settings.SinmaiGameRoot))
        {
            await SendAsync("toast", new { kind = "warning", message = "请先选择 Sinmai 游戏目录" });
            return;
        }

        var id = GetString(payload, "id");
        var chart = _charts.FirstOrDefault(item =>
            item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (chart is null)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先刷新曲目索引" });
            return;
        }

        var inventory = await new InventoryStore(_folder.RootPath).LoadAsync(CancellationToken.None);
        if (!inventory.Charts.TryGetValue(chart.Id, out var record))
        {
            await SendAsync("toast", new { kind = "warning", message = "请先把该曲目下载到本地" });
            return;
        }

        var source = Path.Combine(_folder.RootPath, record.Folder);
        if (!Directory.Exists(source))
        {
            await SendAsync("toast", new { kind = "error", message = "本地曲目文件夹不存在" });
            return;
        }

        await ConvertChartsToSinmaiAsync(new[] { (chart.Id, chart.Title, source) });
    }

    private async Task ConvertAllToSinmaiAsync()
    {
        if (!EnsureReady() || _folder is null || _operationRunning)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.SinmaiGameRoot) ||
            !SinmaiDetector.IsGameRoot(_settings.SinmaiGameRoot))
        {
            await SendAsync("toast", new { kind = "warning", message = "请先选择 Sinmai 游戏目录" });
            return;
        }

        var inventory = await new InventoryStore(_folder.RootPath).LoadAsync(CancellationToken.None);
        var items = new List<(string Id, string Title, string Source)>();
        foreach (var (id, record) in inventory.Charts)
        {
            var source = Path.Combine(_folder.RootPath, record.Folder);
            if (Directory.Exists(source))
            {
                items.Add((id, record.Title, source));
            }
        }

        if (items.Count == 0)
        {
            await SendAsync("toast", new { kind = "info", message = "本地曲目库为空，请先下载曲目" });
            return;
        }

        await ConvertChartsToSinmaiAsync(items);
    }

    // 单首转换（供下载流程在 Sinmai 模式下直接调用，失败会抛出异常）。
    private async Task<SinmaiInstallRecord> ConvertOneToSinmaiAsync(
        ChartItem chart,
        string sourceFolder,
        Func<string, Task> report,
        CancellationToken cancellationToken)
    {
        var template = AcbTemplatePath();
        if (!File.Exists(template))
        {
            throw new InvalidOperationException("缺少 ACB 模板文件（acb-template.acb）");
        }

        if (string.IsNullOrWhiteSpace(_settings.SinmaiGameRoot) ||
            !SinmaiDetector.IsGameRoot(_settings.SinmaiGameRoot))
        {
            throw new InvalidOperationException("请先在游戏管理里选择 Sinmai 目录（选中 Package 文件夹）");
        }

        var installer = new SinmaiInstaller(template);
        var record = await installer.InstallAsync(
            _settings.SinmaiGameRoot,
            BuildSinmaiSettings(),
            sourceFolder,
            chart.Id,
            report,
            cancellationToken);

        _settings.SinmaiInstalled.RemoveAll(r =>
            r.ChartId.Equals(chart.Id, StringComparison.OrdinalIgnoreCase));
        _settings.SinmaiInstalled.Add(record);
        SettingsStore.Save(_settings);
        await SendAsync("sinmaiConverted", new
        {
            id = chart.Id,
            musicId = record.MusicId,
            title = chart.Title
        });
        return record;
    }

    private async Task ConvertChartsToSinmaiAsync(IReadOnlyList<(string Id, string Title, string Source)> items)
    {
        var template = AcbTemplatePath();
        if (!File.Exists(template))
        {
            await SendAsync("toast", new { kind = "error", message = "缺少 ACB 模板文件（acb-template.acb）" });
            return;
        }

        BeginOperation();
        try
        {
            var installer = new SinmaiInstaller(template);
            var settings = BuildSinmaiSettings();
            var gameRoot = _settings.SinmaiGameRoot!;
            var completed = 0;
            var failed = 0;

            foreach (var item in items)
            {
                _operation!.Token.ThrowIfCancellationRequested();
                await SendAsync("operation", new
                {
                    stage = "convert",
                    message = $"转换为 Sinmai 格式：{item.Title}",
                    completed,
                    total = items.Count
                });

                try
                {
                    var record = await installer.InstallAsync(
                        gameRoot,
                        settings,
                        item.Source,
                        item.Id,
                        message => SendAsync("operation", new
                        {
                            stage = "convert",
                            message = $"{item.Title} · {message}",
                            completed,
                            total = items.Count
                        }),
                        _operation!.Token);

                    _settings.SinmaiInstalled.RemoveAll(r =>
                        r.ChartId.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
                    _settings.SinmaiInstalled.Add(record);
                    SettingsStore.Save(_settings);
                    completed++;
                    await SendAsync("sinmaiConverted", new
                    {
                        id = item.Id,
                        musicId = record.MusicId,
                        title = item.Title
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    await SendAsync("toast", new
                    {
                        kind = "error",
                        message = $"{item.Title} 转换失败：{ex.Message}"
                    });
                }
            }

            await SendAsync("operation", new
            {
                stage = "done",
                message = $"Sinmai 转换完成：成功 {completed}，失败 {failed}",
                completed,
                total = items.Count,
                succeeded = completed,
                failed
            });
            await SendAsync("toast", new
            {
                kind = failed == 0 ? "success" : "warning",
                message = failed == 0
                    ? $"已转换 {completed} 首曲目到 Sinmai 新曲栏目"
                    : $"转换完成 {completed} 首，{failed} 首失败"
            });
            await SendSinmaiStatusAsync();
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已停止转换" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "转换失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ImportOnlineCacheAsync(JsonElement payload)
    {
        if (!EnsureReady() || _folder is null || _operationRunning)
        {
            return;
        }

        var id = GetString(payload, "id");
        var chart = _charts.FirstOrDefault(item =>
            item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (chart is null)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先刷新曲目索引" });
            return;
        }

        BeginOperation();
        try
        {
            await SendAsync("operation", new
            {
                stage = "import",
                message = "正在把本地曲目写入在线缓存：" + chart.Title,
                indeterminate = true
            });
            var inventory = await new InventoryStore(_folder.RootPath)
                .LoadAsync(_operation!.Token);
            if (!inventory.Charts.TryGetValue(chart.Id, out var record))
            {
                throw new InvalidDataException("请先下载该曲目到本地");
            }

            var source = Path.Combine(_folder.RootPath, record.Folder);
            if (!Directory.Exists(source))
            {
                throw new InvalidDataException("本地曲目文件夹不存在");
            }

            await OnlineCacheWriter.PublishAsync(
                _folder,
                chart,
                source,
                _operation.Token);
            await SendAsync("operation", new
            {
                stage = "done",
                message = "在线缓存已写入 Cache\\Net\\MajdataNET"
            });
            await SendAsync("toast", new
            {
                kind = "success",
                message = "已写入游戏在线缓存：" + chart.Title
            });
            await SendAsync("chartUpdated", new { id = chart.Id, downloaded = true });
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已取消" });
        }
        catch (Exception ex)
        {
            await SendAsync("operation", new { stage = "error", message = ex.Message });
            await SendAsync("toast", new { kind = "error", message = "写入缓存失败：" + ex.Message });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task SyncAllToCacheAsync()
    {
        if (!EnsureReady() || _folder is null || _operationRunning)
        {
            return;
        }

        if (_charts.Count == 0)
        {
            await SendAsync("toast", new { kind = "warning", message = "请先刷新曲目索引" });
            return;
        }

        BeginOperation();
        try
        {
            var inventory = await new InventoryStore(_folder.RootPath)
                .LoadAsync(_operation!.Token);
            var localCharts = _charts
                .Where(chart => inventory.Charts.ContainsKey(chart.Id))
                .Where(chart => Directory.Exists(Path.Combine(
                    _folder.RootPath,
                    inventory.Charts[chart.Id].Folder)))
                .ToArray();
            await SendAsync("operation", new
            {
                stage = "import",
                message = $"准备写入 {localCharts.Length} 首曲目的在线缓存",
                total = localCharts.Length,
                completed = 0,
                indeterminate = false
            });
            var written = 0;
            var failed = 0;
            for (var index = 0; index < localCharts.Length; index++)
            {
                _operation.Token.ThrowIfCancellationRequested();
                var chart = localCharts[index];
                var record = inventory.Charts[chart.Id];
                try
                {
                    await OnlineCacheWriter.PublishAsync(
                        _folder,
                        chart,
                        Path.Combine(_folder.RootPath, record.Folder),
                        _operation.Token);
                    written++;
                }
                catch
                {
                    failed++;
                }

                await SendAsync("operation", new
                {
                    stage = "import",
                    message = $"正在写入在线缓存：{chart.Title}",
                    completed = index + 1,
                    total = localCharts.Length,
                    succeeded = written,
                    failed
                });
            }

            await SendAsync("operation", new
            {
                stage = "done",
                message = $"在线缓存完成：{written} 首成功，{failed} 首跳过"
            });
            await SendAsync("toast", new
            {
                kind = failed == 0 ? "success" : "warning",
                message = $"已预热 {written} 首在线缓存"
            });
        }
        catch (OperationCanceledException)
        {
            await SendAsync("operation", new { stage = "cancelled", message = "已停止写入缓存" });
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RefreshDashboardAsync()
    {
        if (_folder is null)
        {
            return;
        }

        var inventory = await new InventoryStore(_folder.RootPath)
            .LoadAsync(CancellationToken.None);
        _inventory = inventory;
        _folder = FolderDetector.DetectFrom(_folder.RootPath) ?? _folder;
        await SendAsync("folder", FolderPayload(_folder));
        await SendAsync("stats", new
        {
            folderCount = _folder.ExistingChartFolders,
            trackedCount = inventory.Charts.Count,
            lastSyncAt = inventory.LastSyncAt,
            indexPath = Path.Combine(_folder.RootPath, ".majdata-sync-index.json")
        });
        await PublishCatalogAsync();
        await SendAsync("recent", ReadRecent(inventory));
    }

    private async Task PublishCatalogAsync()
    {
        if (_folder is null)
        {
            return;
        }

        var inventory = await new InventoryStore(_folder.RootPath)
            .LoadAsync(CancellationToken.None);
        _inventory = inventory;
        var hashes = new HashSet<string>(
            inventory.Charts.Values.Select(record => record.Hash),
            StringComparer.Ordinal);
        var items = _charts.Select(chart =>
        {
            var record = inventory.Charts.GetValueOrDefault(chart.Id);
            return new CatalogEntry(
                chart,
                record is not null || hashes.Contains(chart.Hash),
                record is not null &&
                !string.Equals(record.Hash, chart.Hash, StringComparison.Ordinal));
        }).ToArray();
        _catalogSummary = new CatalogSummary(items.Length, items.Count(item => item.Downloaded));
        await SendAsync("catalog", new
        {
            total = items.Length,
            downloaded = _catalogSummary.Downloaded,
            newCount = items.Count(item => !item.Downloaded || item.Stale),
            indexedAt = _lastIndexAt
        });
    }

    private async Task SendCatalogPageAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        if (_folder is null)
        {
            return;
        }

        if (_charts.Count == 0)
        {
            await SendAsync("catalogLoading", new { message = "正在准备曲目索引…" });
            _ = LoadCatalogAfterFolderChangeAsync();
            return;
        }

        var query = payload.Deserialize<CatalogQuery>(JsonOptions.Default) ?? new CatalogQuery();
        var pageSize = Math.Clamp(query.PageSize, 12, 48);
        var inventory = _inventory ?? await new InventoryStore(_folder.RootPath)
            .LoadAsync(cancellationToken);
        _inventory = inventory;
        var summary = _catalogSummary ?? new CatalogSummary(
            _charts.Count,
            _charts.Count(chart => inventory.Charts.ContainsKey(chart.Id)));
        var hashes = new HashSet<string>(
            inventory.Charts.Values.Select(record => record.Hash),
            StringComparer.Ordinal);
        var entries = _charts.Select(chart =>
        {
            var record = inventory.Charts.GetValueOrDefault(chart.Id);
            return new CatalogEntry(
                chart,
                record is not null || hashes.Contains(chart.Hash),
                record is not null &&
                !string.Equals(record.Hash, chart.Hash, StringComparison.Ordinal));
        });

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            entries = entries.Where(entry =>
                entry.Chart.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Chart.Artist.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Chart.Designer.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Chart.Uploader.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Chart.Tags.Concat(entry.Chart.PublicTags)
                    .Any(tag => tag.Contains(search, StringComparison.CurrentCultureIgnoreCase)));
        }

        entries = entries.Where(entry =>
            entry.Chart.HasDifficulty(query.Difficulty ?? "all", query.Level));

        if (query.Status.Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            entries = entries.Where(entry => !entry.Downloaded || entry.Stale);
        }
        else if (query.Status.Equals("downloaded", StringComparison.OrdinalIgnoreCase))
        {
            entries = entries.Where(entry => entry.Downloaded);
        }

        if (TryParseDate(query.DateFrom, out var from))
        {
            entries = entries.Where(entry => entry.Chart.Timestamp.ToLocalTime().Date >= from.Date);
        }

        if (TryParseDate(query.DateTo, out var to))
        {
            entries = entries.Where(entry => entry.Chart.Timestamp.ToLocalTime().Date <= to.Date);
        }

        var filtered = entries.ToList();
        var pageCount = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)pageSize));
        var page = Math.Clamp(query.Page, 0, pageCount - 1);
        var items = filtered.Skip(page * pageSize).Take(pageSize).Select(entry => new
        {
            entry.Chart.Id,
            entry.Chart.Title,
            entry.Chart.Artist,
            entry.Chart.Designer,
            entry.Chart.Uploader,
            entry.Chart.DateText,
            entry.Chart.LevelText,
            entry.Chart.Hash,
            timestamp = entry.Chart.Timestamp,
            tags = entry.Chart.Tags.Concat(entry.Chart.PublicTags).Distinct().Take(4).ToArray(),
            image = entry.Chart.ImageUrl,
            entry.Downloaded,
            entry.Stale
        }).ToArray();

        await SendAsync("catalogPage", new
        {
            total = _charts.Count,
            filtered = filtered.Count,
            downloaded = summary.Downloaded,
            newCount = summary.Total - summary.Downloaded,
            difficulties = BuildDifficultyFilters(_charts),
            page,
            pageSize,
            pageCount,
            items,
            indexedAt = _lastIndexAt
        });
    }

    private static object[] BuildDifficultyFilters(IEnumerable<ChartItem> charts)
    {
        var definitions = new[]
        {
            (Key: "bas", Label: "BAS", Index: 0),
            (Key: "adv", Label: "ADV", Index: 1),
            (Key: "exp", Label: "EXP", Index: 2),
            (Key: "mst", Label: "MST", Index: 3),
            (Key: "remaster", Label: "RE:MASTER", Index: 4)
        };
        var items = charts.ToArray();
        var result = new List<object>();
        foreach (var definition in definitions)
        {
            var levels = items
                .Select(chart => definition.Index < chart.Levels.Count
                    ? chart.Levels[definition.Index]
                    : null)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => ChartItem.TryParseDifficultyLevel(value!))
                .Where(value => value is not null)
                .Select(value => value!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(LevelSortKey)
                .ThenBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            result.Add(new
            {
                key = definition.Key,
                label = definition.Label,
                levels,
                count = items.Count(chart =>
                    chart.HasDifficulty(definition.Key, null))
            });
        }

        result.Add(new
        {
            key = "other",
            label = "其他",
            levels = Array.Empty<string>(),
            count = items.Count(chart => chart.HasDifficulty("other", null))
        });
        result.Add(new
        {
            key = "all",
            label = "全部难度",
            levels = Array.Empty<string>(),
            count = items.Length
        });
        return result.ToArray();
    }

    private static decimal LevelSortKey(string value)
    {
        var digits = new string(value.TakeWhile(ch =>
            char.IsDigit(ch) || ch == '.').ToArray());
        return decimal.TryParse(
            digits,
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var number)
            ? number
            : decimal.MaxValue;
    }

    private object[] ReadRecent(SyncInventory inventory)
    {
        if (_folder is null)
        {
            return [];
        }

        return inventory.Charts.Values
            .OrderByDescending(item => item.DownloadedAt)
            .Take(8)
            .Select(item =>
            {
                var folder = Path.Combine(_folder.RootPath, item.Folder);
                var title = ChartInstaller.FindMaidataTitle(folder) ?? item.Title;
                return (object)new
                {
                    id = item.ChartId,
                    title,
                    artist = item.Artist,
                    folder = item.Folder,
                    downloadedAt = item.DownloadedAt,
                    image = FindImage(folder),
                    hasVideo = item.HasVideo
                };
            })
            .ToArray();
    }

    private async Task OpenFolderAsync()
    {
        var path = _folder?.RootPath;
        if (path is not null && Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
            {
                UseShellExecute = true
            });
        }

        await Task.CompletedTask;
    }

    private void OpenChart(JsonElement payload)
    {
        var id = GetString(payload, "id");
        if (_folder is null || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var inventory = new InventoryStore(_folder.RootPath)
            .LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (inventory.Charts.TryGetValue(id, out var record))
        {
            var path = Path.Combine(_folder.RootPath, record.Folder);
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
        }
    }

    private void OpenUrl(JsonElement payload)
    {
        var id = GetString(payload, "id");
        var url = string.IsNullOrWhiteSpace(id)
            ? ChartApi.SiteUrl
            : $"{ChartApi.SiteUrl}/song?id={Uri.EscapeDataString(id)}";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private static string? FindImage(string folder)
    {
        foreach (var name in new[] { "bg.jpg", "bg.png", "bg.jpeg" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return new Uri(path).AbsoluteUri;
            }
        }

        return null;
    }

    private Task SendSettingsAsync(bool? firstRun = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["concurrency"] = Math.Clamp(_settings.Concurrency, 1, 12),
            ["includeVideo"] = _settings.IncludeVideo,
            ["autoCheck"] = _settings.AutoCheck,
            ["downloadMode"] = _settings.DownloadMode,
            ["useMirrors"] = _settings.UseMirrors,
            ["storageTarget"] = _settings.StorageTarget
        };
        if (firstRun is not null)
        {
            payload["firstRun"] = firstRun.Value;
        }

        return SendAsync("settings", payload);
    }

    private Task SendStateAsync()
    {
        return SendAsync("state", new AppStatus
        {
            OperationRunning = _operationRunning,
            Version = "1.13.0",
            Site = ChartApi.SiteUrl
        });
    }

    private object FolderPayload(FolderInfo? folder) => folder is null
        ? new { detected = false, rootPath = (string?)null }
        : new
        {
            detected = true,
            rootPath = folder.RootPath,
            chartsRoot = folder.ChartsRoot,
            gameRoot = folder.GameRoot,
            automatic = folder.DetectedAutomatically,
            folderCount = folder.ExistingChartFolders,
            trackedCount = folder.SyncedChartFolders
        };

    private bool EnsureReady()
    {
        if (_folder is not null)
        {
            return true;
        }

        if (IsSinmaiMode)
        {
            _folder = BuildSinmaiStagingFolder();
            if (_folder is not null)
            {
                return true;
            }
        }

        _ = SendAsync("toast", new
        {
            kind = "warning",
            message = IsSinmaiMode
                ? "Sinmai 模式需要先在游戏管理里选择 Sinmai 目录"
                : "请先选择 Majdata 的 Original 文件夹"
        });
        return false;
    }

    private void BeginOperation()
    {
        if (_operationRunning)
        {
            return;
        }

        _operation?.Dispose();
        _operation = new CancellationTokenSource();
        _operationRunning = true;
        _ = SendAsync("busy", new { running = true });
    }

    private void EndOperation()
    {
        if (!_operationRunning)
        {
            return;
        }

        _operationRunning = false;
        _ = SendAsync("busy", new { running = false });
        _ = SendStateAsync();
    }

    public Task SendAsync(string type, object payload) =>
        _window?.SendAsync(type, payload) ?? Task.CompletedTask;

    private static string GetString(JsonElement payload, string name)
    {
        return payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool GetBool(JsonElement payload, string name, bool fallback)
    {
        return payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty(name, out var value) &&
               value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;
    }

    private static int GetInt(JsonElement payload, string name, int fallback)
    {
        return payload.ValueKind == JsonValueKind.Object &&
               payload.TryGetProperty(name, out var value) &&
               value.TryGetInt32(out var number)
            ? number
            : fallback;
    }

    private static bool TryParseDate(string? value, out DateTime date)
    {
        return DateTime.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    private static string ResolveStorageTarget(string value) =>
        value is "both" or "local" or "cache" ? value : "both";

    public async Task<int> LoadIndexCountForTestAsync(CancellationToken cancellationToken)
    {
        _charts = await _api.GetAllChartsAsync(null, cancellationToken);
        return _charts.Count;
    }

    public List<ChartItem> SelectChartsForTest(
        IEnumerable<ChartItem> charts,
        SyncInventory inventory,
        SyncRequest request)
        => SelectCharts(charts, inventory, request);

    public FolderInfo? ResolveChartFolderForTest(string chartTarget)
    {
        _settings.ChartTarget = chartTarget;
        return ResolveChartFolder();
    }

    public string SinmaiStagingRootForTest => SinmaiStagingRoot;

    public static object[] BuildDifficultyFiltersForTest(IEnumerable<ChartItem> charts)
        => BuildDifficultyFilters(charts);

    public void Dispose()
    {
        _operationRunning = false;
        _operation?.Cancel();
        _operation?.Dispose();
        _api.Dispose();
    }

    private sealed record CatalogEntry(ChartItem Chart, bool Downloaded, bool Stale);
    private sealed record CatalogSummary(int Total, int Downloaded);
}
