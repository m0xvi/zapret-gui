using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGui.Core
{
    public enum BypassState { Stopped, RunningStandalone, RunningService, Starting, Stopping, Error }

    public sealed class BypassStatus
    {
        public BypassState State { get; init; } = BypassState.Stopped;
        public string StrategyName { get; init; } = "";
        public int? Pid { get; init; }
        public TimeSpan Uptime { get; init; }
        public ServiceState ServiceState { get; init; } = ServiceState.NotInstalled;
        public string ServiceStrategy { get; init; } = "";

        public bool IsRunning => State is BypassState.RunningStandalone or BypassState.RunningService;

        public string StateText => State switch
        {
            BypassState.RunningStandalone => "Обход запущен",
            BypassState.RunningService => "Обход запущен (служба)",
            BypassState.Starting => "Запуск…",
            BypassState.Stopping => "Остановка…",
            BypassState.Error => "Ошибка",
            _ => "Обход выключен"
        };

        public string UptimeText
        {
            get
            {
                if (!IsRunning || Uptime <= TimeSpan.Zero) return "—";
                if (Uptime.TotalHours >= 1) return $"{(int)Uptime.TotalHours} ч {Uptime.Minutes} мин";
                if (Uptime.TotalMinutes >= 1) return $"{Uptime.Minutes} мин {Uptime.Seconds} с";
                return $"{Uptime.Seconds} с";
            }
        }
    }

    public sealed class OperationResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
        public static OperationResult Success(string message = "") => new() { Ok = true, Message = message };
        public static OperationResult Fail(string message) => new() { Ok = false, Message = message };
    }

    /// <summary>
    /// Управление обходом: запуск/остановка winws.exe напрямую или через службу zapret,
    /// а также игровой фильтр и режимы ipset.
    /// </summary>
    public sealed class BypassController
    {
        private readonly AppSettings _settings;
        private readonly Func<string, ServiceState> _queryService;
        private readonly Func<(bool Ok, string Message)> _ensureTcpTimestamps;
        private readonly Func<bool> _isProcessRunning;
        private readonly Action _killProcess;
        private readonly Func<string, IEnumerable<string>, string?, Process?> _startHiddenProcess;
        private Process? _capturedWinws;

        public BypassController(AppSettings settings,
            Func<string, ServiceState>? queryService = null,
            Func<(bool Ok, string Message)>? ensureTcpTimestamps = null,
            Func<bool>? isProcessRunning = null,
            Action? killProcess = null,
            Func<string, IEnumerable<string>, string?, Process?>? startHiddenProcess = null)
        {
            _settings = settings;
            _queryService = queryService ?? WinServices.Query;
            _ensureTcpTimestamps = ensureTcpTimestamps ?? WinServices.EnsureTcpTimestamps;
            _isProcessRunning = isProcessRunning ?? Shell.IsZapretProcessRunning;
            _killProcess = killProcess ?? Shell.KillZapretProcesses;
            _startHiddenProcess = startHiddenProcess ?? ((path, args, workDir) =>
                Shell.StartWithCapture(path, args,
                    static (line, isError) =>
                        AppLog.SvcDebug((isError ? "[winws:err] " : "[winws] ") + line.Trim()),
                    workDir));
        }

        /// <summary>Останавливает перехват вывода winws.exe (сам процесс не трогает).</summary>
        public void StopCapture()
        {
            var captured = Interlocked.Exchange(ref _capturedWinws, null);
            Shell.CancelCapture(captured);
        }

        public string EngineRoot => _settings.EnginePath;
        public string BinDir => Path.Combine(EngineRoot, "bin");
        public string ListsDir => Path.Combine(EngineRoot, "lists");
        public string UtilsDir => Path.Combine(EngineRoot, "utils");
        public string WinwsPath => EngineService.GetWinwsExecutablePath(EngineRoot);

        // ---------------------------------------------------------------- статус

        public BypassStatus GetStatus()
        {
            var serviceState = _queryService(WinServices.ZapretService);
            var serviceInstalled = serviceState != ServiceState.NotInstalled;
            var processes = SafeGetProcesses("winws");
            var running = processes.Count > 0;

            var state = BypassState.Stopped;
            if (serviceState == ServiceState.Running && running) state = BypassState.RunningService;
            else if (running) state = BypassState.RunningStandalone;

            var uptime = TimeSpan.Zero;
            int? pid = null;
            if (running)
            {
                try
                {
                    var process = processes[0];
                    pid = process.Id;
                    uptime = DateTime.Now - process.StartTime;
                }
                catch { }
            }

            foreach (var p in processes) p.Dispose();

            var serviceStrategy = serviceInstalled ? WinServices.GetInstalledStrategyName() : "";
            var strategy = running
                ? (!string.IsNullOrEmpty(serviceStrategy) && state == BypassState.RunningService ? serviceStrategy : _settings.SelectedStrategy)
                : "";

            return new BypassStatus
            {
                State = state,
                StrategyName = strategy,
                Pid = pid,
                Uptime = uptime,
                ServiceState = serviceState,
                ServiceStrategy = serviceStrategy
            };
        }

        private static List<Process> SafeGetProcesses(string name)
        {
            try
            {
                if (string.Equals(name, "winws", StringComparison.OrdinalIgnoreCase))
                    return Process.GetProcessesByName("winws").Concat(Process.GetProcessesByName("winws2")).ToList();
                return Process.GetProcessesByName(name).ToList();
            }
            catch { return new List<Process>(); }
        }

        // ---------------------------------------------------------------- запуск / остановка

        public List<string> BuildArgs(StrategyInfo strategy, GameFilterMode gameFilter)
        {
            var args = BypassArgumentBuilder.Build(
                strategy,
                gameFilter,
                _settings.GameFilterProfileId,
                _settings.CustomGameFilterTcpPorts,
                _settings.CustomGameFilterUdpPorts,
                _settings.SelectedFakeSni,
                EngineRoot,
                _settings.SteamBypassEnabled);
            // Применяем YouTube-специфичные настройки для строгих регионов
            if (!string.IsNullOrWhiteSpace(_settings.YoutubeSniOverride))
            {
                // Заменяем SNI в QUIC-блоке на youtube SNI если задан
                for (int i = 0; i < args.Count; i++)
                {
                    if (args[i].StartsWith("--dpi-desync-fake-quic-mod=") && args[i].Contains("sni="))
                    {
                        // уже есть sni, заменяем
                        var parts = args[i].Split(new[] { "sni=" }, System.StringSplitOptions.None);
                        var prefix = parts[0];
                        var rest = parts[1];
                        var commaIdx = rest.IndexOf(',');
                        var suffix = commaIdx >= 0 ? rest.Substring(commaIdx) : "";
                        args[i] = $"{prefix}sni={_settings.YoutubeSniOverride}{suffix}";
                    }
                    else if (args[i].StartsWith("--dpi-desync-fake-quic=") && i+1 < args.Count && !args[i+1].StartsWith("--dpi-desync-fake-quic-mod="))
                    {
                        // Добавляем mod если его нет
                        args.Insert(i+1, $"--dpi-desync-fake-quic-mod=sni={_settings.YoutubeSniOverride}");
                    }
                }
            }
            if (_settings.DisableQuicFake)
            {
                // Удаляем fake QUIC для теста в регионах где QUIC режется
                args = args.Where(a => !a.StartsWith("--dpi-desync-fake-quic")).ToList();
                // Для QUIC-блока оставляем только fake без quic
                if (!args.Any(a => a.Contains("--filter-udp=443") && a.Contains("fake")))
                {
                    // если удалили всё, добавляем заглушку
                }
            }
            // Phasmophobia EU: wss через Hetzner ломается от fake с sni=gosuslugi — меняем SNI на photonengine.io когда включён игровой режим и Phasmophobia
            if (_settings.GameModeActive && _settings.EnabledGameBypassIds.Contains("phasmophobia"))
            {
                for (int i = 0; i < args.Count; i++)
                {
                    if (args[i].StartsWith("--dpi-desync-fake-tls-mod=") && args[i].Contains("sni="))
                    {
                        // первый блок (hostlist) — меняем SNI на photon для Hetzner, не трогаем QUIC-блок
                        args[i] = System.Text.RegularExpressions.Regex.Replace(args[i], @"sni=[^,\s]+", "sni=photonengine.io");
                        break;
                    }
                }
            }
            return args;
        }

        public async Task<OperationResult> StartAsync(StrategyInfo strategy, GameFilterMode gameFilter, bool showConsole,
            CancellationToken ct = default, bool testMode = false)
        {
            if (!File.Exists(WinwsPath))
                return OperationResult.Fail("Не найден исполняемый файл движка (bin\\winws.exe или bin\\winws2.exe). Скачайте или обновите движок на странице «Обновления».");

            var serviceState = _queryService(WinServices.ZapretService);
            if (serviceState == ServiceState.Running)
                return OperationResult.Fail("Обход уже запущен как служба. Остановите службу или удалите её " +
                                            "(кнопка «Удалить службу»), чтобы запускать обход вручную.");

            if (_isProcessRunning())
            {
                AppLog.SvcWarn("Найден запущенный winws.exe — перезапускаю с новой стратегией");
                _killProcess();
                await Shell.WaitForAsync(() => !_isProcessRunning(), 5000).ConfigureAwait(false);
            }

            StrategyParser.EnsureUserLists(EngineRoot);
            SteamBypass.Ensure(_settings);
            PhotonRegions.Ensure(_settings);
            _ensureTcpTimestamps();

            var args = BuildArgs(strategy, gameFilter);
            AppLog.SvcInfo($"Запуск стратегии «{strategy.Name}»: {args.Count} аргументов");

            Process? process;
            if (showConsole)
            {
                process = Shell.StartDetached(WinwsPath, args, BinDir, createNoWindow: false);
            }
            else
            {
                // Скрытый режим: перехватываем вывод winws.exe в журнал (категория «Обход»).
                // Видно на странице «Журнал» с включённым фильтром «Отладка».
                StopCapture();
                process = _startHiddenProcess(WinwsPath, args, BinDir);
                _capturedWinws = process;
            }
            if (process == null)
                return OperationResult.Fail("winws.exe не запустился. Проверьте антивирус (WinDivert) и права администратора.");

            var started = await Shell.WaitForAsync(() =>
            {
                try { return !process.HasExited && _isProcessRunning(); }
                catch { return false; }
            }, 6000).ConfigureAwait(false);
            if (started)
            {
                // Не принимать короткий всплеск процесса за успешный запуск: это важно
                // для диагностики ошибок winws.exe и восстановления прежнего состояния.
                await Task.Delay(100).ConfigureAwait(false);
                try { started = !process.HasExited && _isProcessRunning(); }
                catch { started = false; }
            }
            if (!started)
            {
                StopCapture();
                return OperationResult.Fail("winws.exe завершился сразу после запуска. Запустите диагностику: скорее всего конфликт с другим обходом.");
            }

            if (!testMode)
            {
                _settings.SelectedStrategy = strategy.Name;
                _settings.BypassManuallyStopped = false;
                SettingsStore.Save(_settings);

                // Мягкая проверка обновлений — как это делает general.bat
                if (_settings.AutoCheckEngineUpdates)
                    _ = Task.Run(() => CheckEngineUpdateQuietAsync(ct), ct);
            }

            return OperationResult.Success($"Стратегия «{strategy.Name}» запущена");
        }

        /// <summary>
        /// Бесшовное переключение стратегии без ручной остановки обхода.
        /// Сохраняет текущий режим: если обход запущен как служба — переустанавливает службу
        /// с новой стратегией, если как отдельный процесс — перезапускает процесс.
        /// Если обход выключен — просто запускает стратегию.
        /// </summary>
        public async Task<OperationResult> SwitchToStrategyAsync(StrategyInfo strategy, GameFilterMode gameFilter, bool showConsole,
            CancellationToken ct = default)
        {
            var status = GetStatus();
            // Служба имеет приоритет: если она Running/StartPending/StopPending — переустановку службы,
            // даже если winws-процесс ещё не виден (гонка при старте). Это решает кейс «автостратегия
            // как служба → нельзя переключить на обычную без ручной остановки».
            if (status.ServiceState == ServiceState.Running
                || status.ServiceState == ServiceState.StartPending
                || status.ServiceState == ServiceState.StopPending)
            {
                AppLog.SvcInfo($"Бесшовное переключение: служба zapret с «{status.ServiceStrategy}» → «{strategy.Name}»");
                return await InstallServiceAsync(strategy, gameFilter, ct).ConfigureAwait(false);
            }
            if (status.IsRunning)
            {
                AppLog.SvcInfo($"Бесшовное переключение: standalone «{status.StrategyName}» → «{strategy.Name}»");
                await StopAsync(ct).ConfigureAwait(false);
                return await StartAsync(strategy, gameFilter, showConsole, ct).ConfigureAwait(false);
            }
            return await StartAsync(strategy, gameFilter, showConsole, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Запускает стратегию во временном режиме, проверяет YouTube/Discord/GitHub
        /// и затем возвращает прежнее состояние обхода. Настройки пользователя не меняются.
        /// </summary>
        public async Task<StrategyTestResult> TestStrategyAsync(StrategyInfo strategy,
            CancellationToken ct = default, IProgress<string>? progress = null)
        {
            var startedAt = DateTime.UtcNow;
            if (!File.Exists(WinwsPath))
            {
                return new StrategyTestResult
                {
                    Strategy = strategy,
                    ErrorMessage = "Не найден bin\\winws.exe или bin\\winws2.exe"
                };
            }

            var legacy = LegacyZapret.Detect(_settings);
            if (legacy.HasConflict)
            {
                return new StrategyTestResult
                {
                    Strategy = strategy,
                    ErrorMessage = "Найден другой запущенный запрет. Сначала разрешите конфликт на странице «Обзор»."
                };
            }

            var before = GetStatus();
            var recoveryStartedAt = DateTime.Now;
            var recoveryActions = new List<string>();
            var recoveryIssue = "";
            var restoreService = before.State == BypassState.RunningService;
            var restoreStandalone = before.State == BypassState.RunningStandalone;
            var previousName = before.ServiceStrategy.Length > 0
                ? before.ServiceStrategy
                : _settings.SelectedStrategy;

            try
            {
                if (before.IsRunning)
                {
                    progress?.Report("Останавливаю текущий обход…");
                    var stopped = await StopAsync(ct).ConfigureAwait(false);
                    if (!stopped.Ok)
                    {
                        return new StrategyTestResult
                        {
                            Strategy = strategy,
                            ErrorMessage = stopped.Message,
                            Elapsed = DateTime.UtcNow - startedAt
                        };
                    }
                }

                progress?.Report($"Запускаю пробный процесс со стратегией «{strategy.Name}»…");
                var start = await StartAsync(strategy,
                    EngineService.GetGameFilterMode(EngineRoot), false, ct, testMode: true).ConfigureAwait(false);
                if (!start.Ok)
                {
                    return new StrategyTestResult
                    {
                        Strategy = strategy,
                        ErrorMessage = start.Message,
                        Elapsed = DateTime.UtcNow - startedAt
                    };
                }

                // Даём winws.exe загрузить WinDivert и начать обрабатывать трафик.
                progress?.Report("Ожидаю инициализацию WinDivert…");
                await Task.Delay(1200, ct).ConfigureAwait(false);
                var checks = await ConnectionTester.RunAsync(_settings, ct, progress).ConfigureAwait(false);
                return new StrategyTestResult
                {
                    Strategy = strategy,
                    Started = true,
                    Checks = checks,
                    Elapsed = DateTime.UtcNow - startedAt
                };
            }
            catch (OperationCanceledException)
            {
                return new StrategyTestResult
                {
                    Strategy = strategy,
                    ErrorMessage = "Проверка отменена",
                    Elapsed = DateTime.UtcNow - startedAt
                };
            }
            catch (Exception ex)
            {
                AppLog.SvcWarn($"Ошибка проверки стратегии «{strategy.Name}»: {ex.Message}");
                return new StrategyTestResult
                {
                    Strategy = strategy,
                    ErrorMessage = ex.Message,
                    Elapsed = DateTime.UtcNow - startedAt
                };
            }
            finally
            {
                try
                {
                    var stopped = await StopAsync().ConfigureAwait(false);
                    if (stopped.Ok) recoveryActions.Add("временный процесс остановлен");
                    else recoveryIssue = stopped.Message;
                }
                catch (Exception ex)
                {
                    recoveryIssue = "не удалось остановить временный процесс: " + ex.Message;
                }

                try
                {
                    if (restoreService)
                    {
                        var result = WinServices.Start(WinServices.ZapretService);
                        var running = await Shell.WaitForAsync(
                            () => _queryService(WinServices.ZapretService) == ServiceState.Running,
                            15000).ConfigureAwait(false);
                        if (!result.Ok || !running)
                            recoveryIssue = "не удалось вернуть службу zapret";
                        else
                            recoveryActions.Add("служба zapret восстановлена");
                    }
                    else if (restoreStandalone && previousName.Length > 0)
                    {
                        var previous = StrategyParser.LoadAll(EngineRoot)
                            .FirstOrDefault(s => s.Name.Equals(previousName, StringComparison.OrdinalIgnoreCase))
                            ?? StrategyCandidateStore.FindStrategy(previousName);
                        if (previous != null)
                        {
                            var restored = await StartAsync(previous,
                                EngineService.GetGameFilterMode(EngineRoot), _settings.ShowWinwsConsole).ConfigureAwait(false);
                            if (restored.Ok) recoveryActions.Add("прежняя стратегия восстановлена");
                            else recoveryIssue = restored.Message;
                        }
                    }
                }
                catch (Exception ex)
                {
                    recoveryIssue = "не удалось восстановить прежнее состояние: " + ex.Message;
                    AppLog.SvcWarn("Не удалось восстановить прежнее состояние обхода: " + ex.Message);
                }

                var after = GetStatus();
                var restoredState = string.IsNullOrWhiteSpace(recoveryIssue) &&
                    ((!before.IsRunning && !after.IsRunning) ||
                     (restoreService && after.State == BypassState.RunningService) ||
                     (restoreStandalone && after.State == BypassState.RunningStandalone));
                RecoveryJournalStore.Append(
                    "Пробная проверка стратегии «" + strategy.Name + "»",
                    before.State.ToString(), after.State.ToString(), restoredState,
                    string.Join("; ", recoveryActions), recoveryIssue, recoveryStartedAt);
            }
        }

        /// <summary>
        /// Запускает DPI-suite в прямом режиме: временно убирает активный обход,
        /// переводит ipset в режим any как в оригинальном test zapret.ps1 и
        /// обязательно восстанавливает состояние после проверки.
        /// </summary>
        public async Task<DpiCheckSnapshot> RunDpiCheckAsync(string? customHost,
            IProgress<string>? progress = null, CancellationToken ct = default, int? maxTargets = null,
            StrategyInfo? temporaryStrategy = null)
        {
            var before = GetStatus();
            var restoreService = before.State == BypassState.RunningService;
            var restoreStandalone = before.State == BypassState.RunningStandalone;
            var previousName = before.ServiceStrategy.Length > 0 ? before.ServiceStrategy : _settings.SelectedStrategy;
            var ipsetPath = Path.Combine(EngineRoot, "lists", "ipset-all.txt");
            var ipsetBefore = EngineService.GetIpsetMode(EngineRoot);
            var ipsetBytesBefore = File.Exists(ipsetPath) ? File.ReadAllBytes(ipsetPath) : null;
            var ipsetChanged = false;
            var temporaryStarted = false;

            try
            {
                if (before.IsRunning)
                {
                    var stopped = await StopAsync(CancellationToken.None).ConfigureAwait(false);
                    if (!stopped.Ok)
                        AppLog.SvcWarn("Не удалось полностью остановить обход перед DPI-suite: " + stopped.Message);
                }

                if (ipsetBytesBefore != null && ipsetBefore != IpsetMode.Any)
                {
                    // Для теста сохраняем байты в памяти, не трогая штатный .backup
                    // движка. Это не ломает обновление и пользовательский режим ipset.
                    File.WriteAllBytes(ipsetPath, Array.Empty<byte>());
                    ipsetChanged = true;
                    AppLog.SvcInfo("DPI-suite: ipset временно переведён в режим any");
                }

                if (temporaryStrategy != null)
                {
                    var started = await StartAsync(temporaryStrategy,
                        EngineService.GetGameFilterMode(EngineRoot), false, ct,
                        testMode: true).ConfigureAwait(false);
                    if (!started.Ok)
                        throw new InvalidOperationException("Не удалось запустить временную стратегию для DPI-suite: " + started.Message);
                    temporaryStarted = true;
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                }

                return await DpiCheckerService.RunAsync(customHost, progress, ct, maxTargets)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (temporaryStarted)
                {
                    try
                    {
                        var stopped = await StopAsync(CancellationToken.None).ConfigureAwait(false);
                        if (!stopped.Ok)
                            AppLog.SvcWarn("Не удалось остановить временную стратегию после DPI-suite: " + stopped.Message);
                    }
                    catch (Exception ex)
                    {
                        AppLog.SvcWarn("Ошибка остановки временной стратегии после DPI-suite: " + ex.Message);
                    }
                }

                try
                {
                    if (ipsetChanged && ipsetBytesBefore != null)
                    {
                        File.WriteAllBytes(ipsetPath, ipsetBytesBefore);
                        AppLog.SvcInfo("DPI-suite: исходный режим ipset восстановлен");
                    }
                }
                catch (Exception ex)
                {
                    AppLog.SvcWarn("Ошибка восстановления ipset после DPI-suite: " + ex.Message);
                }

                try
                {
                    if (restoreService)
                    {
                        var result = WinServices.Start(WinServices.ZapretService);
                        var running = await Shell.WaitForAsync(
                            () => _queryService(WinServices.ZapretService) == ServiceState.Running,
                            15000).ConfigureAwait(false);
                        if (!result.Ok || !running)
                            AppLog.SvcWarn("Не удалось восстановить службу zapret после DPI-suite");
                    }
                    else if (restoreStandalone && previousName.Length > 0)
                    {
                        var previous = StrategyParser.LoadAll(EngineRoot)
                            .FirstOrDefault(s => s.Name.Equals(previousName, StringComparison.OrdinalIgnoreCase))
                            ?? StrategyCandidateStore.FindStrategy(previousName);
                        if (previous != null)
                        {
                            var restored = await StartAsync(previous,
                                EngineService.GetGameFilterMode(EngineRoot), _settings.ShowWinwsConsole,
                                CancellationToken.None).ConfigureAwait(false);
                            if (!restored.Ok)
                                AppLog.SvcWarn("Не удалось восстановить прежнюю стратегию после DPI-suite: " + restored.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.SvcWarn("Ошибка восстановления обхода после DPI-suite: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Сравнивает ресурс без обхода и с текущей стратегией. Это единственный способ
        /// отличить сбой самой стратегии от внешней блокировки без ручной проверки.
        /// Проверка кратко останавливает обход и затем возвращает прежнее состояние.
        /// </summary>
        public async Task<ResourceDiagnosisResult> DiagnoseResourceAsync(MonitorTarget target,
            CancellationToken ct = default)
        {
            var before = GetStatus();
            var recoveryStartedAt = DateTime.Now;
            var recoveryActions = new List<string>();
            var recoveryIssue = "";
            var restoreService = before.State == BypassState.RunningService;
            var restoreStandalone = before.State == BypassState.RunningStandalone;
            var previousName = before.ServiceStrategy.Length > 0 ? before.ServiceStrategy : _settings.SelectedStrategy;
            ResourceProbeResult direct;
            ResourceProbeResult withBypass;

            try
            {
                if (before.IsRunning)
                    await StopAsync(ct).ConfigureAwait(false);

                direct = await ResourceProbe.CheckAsync(target, ct).ConfigureAwait(false);
                var currentName = before.ServiceStrategy.Length > 0 ? before.ServiceStrategy : _settings.SelectedStrategy;
                var strategies = StrategyParser.LoadAll(EngineRoot);
                var strategy = strategies.FirstOrDefault(s => s.Name.Equals(currentName, StringComparison.OrdinalIgnoreCase))
                    ?? StrategyCandidateStore.FindStrategy(currentName)
                    ?? strategies.FirstOrDefault();

                if (strategy == null)
                {
                    return WithExecutionContext(new ResourceDiagnosisResult
                    {
                        Target = target,
                        Direct = direct,
                        WithBypass = direct,
                        Kind = ResourceDiagnosisKind.Unknown,
                        Level = "не определён",
                        Confidence = "низкая",
                        Summary = "Нет стратегии для сравнения. Выберите стратегию на странице «Стратегии»."
                    }, before, "");
                }

                var start = await StartAsync(strategy,
                    EngineService.GetGameFilterMode(EngineRoot), false, ct, testMode: true).ConfigureAwait(false);
                if (!start.Ok)
                {
                    withBypass = new ResourceProbeResult
                    {
                        Target = target,
                        Details = start.Message,
                        Kind = ResourceResultKind.Unknown
                    };
                }
                else
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    withBypass = await ResourceProbe.CheckAsync(target, ct).ConfigureAwait(false);
                }

                var diagnosis = BuildDiagnosis(target, direct, withBypass);
                return WithExecutionContext(diagnosis, before, strategy.Name);
            }
            catch (Exception ex)
            {
                AppLog.SvcWarn($"Не удалось сравнить ресурс «{target.Name}»: {ex.Message}");
                var failed = new ResourceProbeResult
                {
                    Target = target,
                    Details = ex.Message,
                    Kind = ResourceResultKind.Unknown
                };
                return WithExecutionContext(new ResourceDiagnosisResult
                {
                    Target = target,
                    Direct = failed,
                    WithBypass = failed,
                    Kind = ResourceDiagnosisKind.Unknown,
                    Level = "не определён",
                    Confidence = "низкая",
                    Summary = "Не удалось выполнить сравнение: " + ex.Message
                }, before, _settings.SelectedStrategy);
            }
            finally
            {
                try
                {
                    var stopped = await StopAsync().ConfigureAwait(false);
                    if (stopped.Ok) recoveryActions.Add("временный процесс остановлен");
                    else recoveryIssue = stopped.Message;
                }
                catch (Exception ex)
                {
                    recoveryIssue = "не удалось остановить временный процесс: " + ex.Message;
                }
                try
                {
                    if (restoreService)
                    {
                        WinServices.Start(WinServices.ZapretService);
                        var running = await Shell.WaitForAsync(
                            () => _queryService(WinServices.ZapretService) == ServiceState.Running,
                            15000).ConfigureAwait(false);
                        if (running) recoveryActions.Add("служба zapret восстановлена");
                        else recoveryIssue = "не удалось вернуть службу zapret";
                    }
                    else if (restoreStandalone && previousName.Length > 0)
                    {
                        var previous = StrategyParser.LoadAll(EngineRoot)
                            .FirstOrDefault(s => s.Name.Equals(previousName, StringComparison.OrdinalIgnoreCase))
                            ?? StrategyCandidateStore.FindStrategy(previousName);
                        if (previous != null)
                        {
                            var restored = await StartAsync(previous, EngineService.GetGameFilterMode(EngineRoot),
                                _settings.ShowWinwsConsole).ConfigureAwait(false);
                            if (restored.Ok) recoveryActions.Add("прежняя стратегия восстановлена");
                            else recoveryIssue = restored.Message;
                        }
                    }
                }
                catch (Exception ex)
                {
                    recoveryIssue = "не удалось восстановить обход после сравнения: " + ex.Message;
                    AppLog.SvcWarn("Не удалось восстановить обход после сравнения: " + ex.Message);
                }

                var after = GetStatus();
                var restoredState = string.IsNullOrWhiteSpace(recoveryIssue) &&
                    ((!before.IsRunning && !after.IsRunning) ||
                     (restoreService && after.State == BypassState.RunningService) ||
                     (restoreStandalone && after.State == BypassState.RunningStandalone));
                RecoveryJournalStore.Append(
                    "Сравнение ресурса «" + target.Name + "»",
                    before.State.ToString(), after.State.ToString(), restoredState,
                    string.Join("; ", recoveryActions), recoveryIssue, recoveryStartedAt);
            }
        }

        /// <summary>
        /// Проверяет конкретную стратегию непосредственно на игровом ресурсе и возвращает
        /// TCP-задержку. Пользовательские настройки и исходное состояние обхода восстанавливаются.
        /// </summary>
        public async Task<ResourceProbeResult> TestStrategyOnResourceAsync(StrategyInfo strategy,
            MonitorTarget target, CancellationToken ct = default)
        {
            var before = GetStatus();
            var restoreService = before.State == BypassState.RunningService;
            var restoreStandalone = before.State == BypassState.RunningStandalone;
            var previousName = before.ServiceStrategy.Length > 0 ? before.ServiceStrategy : _settings.SelectedStrategy;

            try
            {
                if (before.IsRunning)
                {
                    var stopped = await StopAsync(ct).ConfigureAwait(false);
                    if (!stopped.Ok)
                        return new ResourceProbeResult
                        {
                            Target = target,
                            Kind = ResourceResultKind.Unknown,
                            Details = stopped.Message
                        };
                }

                var start = await StartAsync(strategy,
                    EngineService.GetGameFilterMode(EngineRoot), false, ct, testMode: true).ConfigureAwait(false);
                if (!start.Ok)
                    return new ResourceProbeResult
                    {
                        Target = target,
                        Kind = ResourceResultKind.Unknown,
                        Details = start.Message
                    };

                await Task.Delay(1000, ct).ConfigureAwait(false);
                return await ResourceProbe.CheckAsync(target, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new ResourceProbeResult
                {
                    Target = target,
                    Kind = ResourceResultKind.Unknown,
                    Details = "Проверка отменена"
                };
            }
            catch (Exception ex)
            {
                return new ResourceProbeResult
                {
                    Target = target,
                    Kind = ResourceResultKind.Unknown,
                    Details = ex.Message
                };
            }
            finally
            {
                try { await StopAsync().ConfigureAwait(false); } catch { }
                try
                {
                    if (restoreService)
                    {
                        WinServices.Start(WinServices.ZapretService);
                        await Shell.WaitForAsync(
                            () => _queryService(WinServices.ZapretService) == ServiceState.Running,
                            15000).ConfigureAwait(false);
                    }
                    else if (restoreStandalone && previousName.Length > 0)
                    {
                        var previous = StrategyParser.LoadAll(EngineRoot)
                            .FirstOrDefault(s => s.Name.Equals(previousName, StringComparison.OrdinalIgnoreCase))
                            ?? StrategyCandidateStore.FindStrategy(previousName);
                        if (previous != null)
                            await StartAsync(previous, EngineService.GetGameFilterMode(EngineRoot),
                                _settings.ShowWinwsConsole).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.SvcWarn("Не удалось восстановить обход после проверки игры: " + ex.Message);
                }
            }
        }

        private static ResourceDiagnosisResult WithExecutionContext(ResourceDiagnosisResult result,
            BypassStatus before, string strategyName)
            => new()
            {
                Target = result.Target,
                Direct = result.Direct,
                WithBypass = result.WithBypass,
                Kind = result.Kind,
                Level = result.Level,
                Confidence = result.Confidence,
                Summary = result.Summary,
                CheckedAt = DateTime.Now,
                StrategyName = strategyName,
                BypassWasRunning = before.IsRunning,
                BypassMode = before.State.ToString(),
                NetworkAdapters = NetworkDiagnosticTools.GetActiveAdapterSummary()
            };

        private static ResourceDiagnosisResult BuildDiagnosis(MonitorTarget target,
            ResourceProbeResult direct, ResourceProbeResult withBypass)
        {
            if (direct.Ok && withBypass.Ok)
            {
                if (target.IsGame && withBypass.Milliseconds > direct.Milliseconds * 1.5 + 30)
                    return new ResourceDiagnosisResult
                    {
                        Target = target, Direct = direct, WithBypass = withBypass,
                        Kind = ResourceDiagnosisKind.StrategyBreaks, Level = "стратегия повышает пинг",
                        Confidence = "средняя",
                        Summary = $"Игра отвечает, но с текущей стратегией задержка выросла с {direct.Milliseconds} до {withBypass.Milliseconds} мс. Это похоже на неподходящую стратегию, а не на медленный интернет."
                    };
                return new ResourceDiagnosisResult
                {
                    Target = target, Direct = direct, WithBypass = withBypass,
                    Kind = ResourceDiagnosisKind.Available, Level = "нет блокировки",
                    Confidence = "высокая",
                    Summary = "Ресурс доступен и без обхода, и с ним."
                };
            }
            if (!direct.Ok && withBypass.Ok)
                return new ResourceDiagnosisResult
                {
                    Target = target, Direct = direct, WithBypass = withBypass,
                    Kind = ResourceDiagnosisKind.BypassHelps, Level = "вероятна блокировка DPI",
                    Confidence = "высокая",
                    Summary = "Без обхода ресурс недоступен, а с текущей стратегией открывается. Вероятна блокировка DPI/провайдера; точное имя провайдера определить по локальной проверке нельзя."
                };
            if (direct.Ok && !withBypass.Ok)
                return new ResourceDiagnosisResult
                {
                    Target = target, Direct = direct, WithBypass = withBypass,
                    Kind = ResourceDiagnosisKind.StrategyBreaks, Level = "стратегия мешает",
                    Confidence = "высокая",
                    Summary = "Без обхода ресурс открывается, а с текущей стратегией — нет. Стратегию нужно заменить."
                };
            var directStage = FailureStage(direct);
            var bypassStage = FailureStage(withBypass);
            var sameStage = string.Equals(directStage, bypassStage, StringComparison.OrdinalIgnoreCase);
            var stageSummary = sameStage
                ? $"Оба прогона остановились на этапе «{directStage}»."
                : $"Напрямую сбой на этапе «{directStage}», с обходом — «{bypassStage}».";
            return new ResourceDiagnosisResult
            {
                Target = target, Direct = direct, WithBypass = withBypass,
                Kind = ResourceDiagnosisKind.ProviderOrServerIssue, Level = "обход не помог",
                Confidence = sameStage ? "средняя" : "низкая",
                Summary = $"Ресурс не ответил ни напрямую, ни с текущей стратегией. {stageSummary} " +
                    $"Напрямую: {direct.Details}; с обходом: {withBypass.Details}. Это не доказывает блокировку конкретного провайдера: возможны фильтрация/маршрут, отказ узла или локальная сетевая защита. Сравните отчёт с другим подключением или VPN."
            };
        }

        private static string FailureStage(ResourceProbeResult probe)
        {
            if (!probe.DnsTested && !probe.TcpTested && probe.Kind == ResourceResultKind.Unknown)
                return "проба не выполнена";
            if (!probe.DnsTested || !probe.DnsOk) return "DNS";
            if (!probe.TcpOk) return "TCP";
            if (probe.TlsTested && !probe.TlsOk) return "TLS";
            if (probe.HttpTested && probe.HttpStatusCode is >= 500) return "HTTP-сервер";
            if (!probe.Ok) return "HTTPS-запрос";
            return "не определён";
        }

        public async Task<OperationResult> StopAsync(CancellationToken ct = default)
        {
            StopCapture();
            var serviceState = _queryService(WinServices.ZapretService);
            if (serviceState == ServiceState.Running)
            {
                WinServices.Stop(WinServices.ZapretService);
                await Shell.WaitForAsync(
                    () => _queryService(WinServices.ZapretService) != ServiceState.Running, 15000).ConfigureAwait(false);
            }

            if (_isProcessRunning())
            {
                _killProcess();
                await Shell.WaitForAsync(() => !_isProcessRunning(), 8000).ConfigureAwait(false);
                AppLog.SvcInfo("Обход остановлен");
                return OperationResult.Success("Обход остановлен");
            }

            return OperationResult.Success("Обход уже был остановлен");
        }

        private async Task CheckEngineUpdateQuietAsync(CancellationToken ct)
        {
            try
            {
                var current = EngineService.ReadVersion(EngineRoot);
                var latest = await EngineService.GetLatestVersionTextAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(latest) && EngineService.CompareVersions(latest, current) > 0)
                    AppLog.SvcWarn($"Доступна новая версия движка: {latest} (установлена {current})");
            }
            catch { }
        }

        // ---------------------------------------------------------------- подготовка к обновлению

        /// <summary>
        /// Безопасная подготовка к перезаписи файлов движка.
        /// Останавливает обход (службу zapret и winws.exe), завершает зависшие процессы,
        /// останавливает службы WinDivert/WinDivert14 и ждёт выгрузки драйвера из ядра Windows.
        /// Без этого перезапись bin\WinDivert64.sys «на лету» заканчивается BSOD.
        /// Возвращает true, если обход работал (после обновления его стоит перезапустить).
        /// </summary>
        public async Task<bool> PrepareForEngineUpdateAsync(CancellationToken ct = default)
        {
            var wasRunning = GetStatus().IsRunning;
            AppLog.SvcInfo("Подготовка к обновлению движка: останавливаю обход…");

            try
            {
                // 1. Штатная остановка: служба zapret + процесс winws.exe
                await StopAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.SvcWarn("Ошибка при остановке обхода перед обновлением: " + ex.Message);
            }

            // 2. Добиваем зависшие процессы winws.exe (служба могла оставить процесс)
            if (_isProcessRunning())
            {
                AppLog.SvcInfo("Завершаю зависший процесс winws.exe…");
                _killProcess();
                await Shell.WaitForAsync(() => !_isProcessRunning(), 8000).ConfigureAwait(false);
            }

            if (_isProcessRunning())
            {
                AppLog.SvcWarn("Процесс winws.exe не завершился — файлы движка могут быть заблокированы");
            }

            // 3. Останавливаем службы WinDivert, чтобы ядро отпустило WinDivert64.sys
            try
            {
                await WinServices.StopForEngineUpdateAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.SvcWarn("Ошибка при остановке служб WinDivert: " + ex.Message);
            }

            // 4. Ждём выгрузки драйвера из ядра (с паузой 2 с внутри)
            try
            {
                await WinServices.WaitForDriverUnloadAsync(EngineRoot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.SvcWarn("Ошибка при ожидании выгрузки драйвера: " + ex.Message);
            }

            if (ct.IsCancellationRequested)
                AppLog.SvcWarn("Подготовка к обновлению была отменена");

            AppLog.SvcInfo(wasRunning
                ? "Обход остановлен, драйвер выгружен — можно обновлять файлы"
                : "Обход не работал — файлы движка свободны для обновления");
            return wasRunning;
        }

        // ---------------------------------------------------------------- служба

        public async Task<OperationResult> InstallServiceAsync(StrategyInfo strategy, GameFilterMode gameFilter,
            CancellationToken ct = default)
        {
            if (!File.Exists(WinwsPath))
                return OperationResult.Fail("Не найден исполняемый файл движка (bin\\winws.exe или bin\\winws2.exe). Скачайте или обновите движок на странице «Обновления».");

            if (_isProcessRunning() && _queryService(WinServices.ZapretService) != ServiceState.Running)
            {
                _killProcess();
                await Shell.WaitForAsync(() => !_isProcessRunning(), 5000).ConfigureAwait(false);
            }

            StrategyParser.EnsureUserLists(EngineRoot);
            SteamBypass.Ensure(_settings);
            PhotonRegions.Ensure(_settings);
            _ensureTcpTimestamps();

            var args = BuildArgs(strategy, gameFilter);
            var imagePath = "\"" + WinwsPath + "\" " + string.Join(" ", args.Select(QuoteIfNeeded));

            AppLog.SvcInfo($"Установка службы zapret со стратегией «{strategy.Name}»");
            // v2.2.2: пересоздание службы не должно возвращать автозапуск, который пользователь
            // выключил на «Обзоре». Запоминаем тип запуска и восстанавливаем его после sc create.
            var previousStartType = WinServices.GetStartType(WinServices.ZapretService);
            WinServices.Delete(WinServices.ZapretService);

            var create = WinServices.Create(WinServices.ZapretService, imagePath, "zapret", "Zapret DPI bypass software");
            if (!create.Ok)
                return OperationResult.Fail("sc create не сработал: " + create.All);

            if (previousStartType == ServiceStartType.Demand || previousStartType == ServiceStartType.Disabled)
            {
                WinServices.SetStartType(WinServices.ZapretService, false);
                AppLog.SvcInfo("Автозапуск службы сохранён выключенным (start= demand)");
            }

            WinServices.SetInstalledStrategyName(strategy.Name);

            var start = WinServices.Start(WinServices.ZapretService);
            var running = await Shell.WaitForAsync(
                () => _queryService(WinServices.ZapretService) == ServiceState.Running, 15000).ConfigureAwait(false);

            // sc.exe may return a non-zero result if the service auto-started immediately
            // after creation and was already RUNNING by the time `sc start` executed.
            // The observed SCM state is authoritative; don't report a false start failure.
            if (!running)
            {
                var finalState = _queryService(WinServices.ZapretService);
                return OperationResult.Fail(
                    "Служба создана, но не перешла в состояние RUNNING (состояние: " + finalState + "): " + start.All);
            }
            if (!start.Ok)
                AppLog.SvcWarn("sc start вернул ошибку, но служба zapret уже работает; считаю запуск успешным: " + start.All);

            _settings.SelectedStrategy = strategy.Name;
            _settings.BypassManuallyStopped = false;
            SettingsStore.Save(_settings);
            return OperationResult.Success($"Служба zapret установлена со стратегией «{strategy.Name}»");
        }

        public async Task<OperationResult> RemoveServiceAsync()
        {
            var report = WinServices.RemoveEverything();
            await Task.Delay(500).ConfigureAwait(false);
            return OperationResult.Success(string.Join("; ", report));
        }

        public bool IsServiceInstalled() => _queryService(WinServices.ZapretService) != ServiceState.NotInstalled;

        private static string QuoteIfNeeded(string argument)
            => argument.Contains(' ') && !argument.StartsWith("\"", StringComparison.Ordinal)
                ? "\"" + argument + "\""
                : argument;
    }
}
