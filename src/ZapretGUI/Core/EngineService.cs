using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGui.Core
{
    public sealed class ReleaseAsset
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string DownloadUrl { get; set; } = "";
        /// <summary>SHA-256 от GitHub API, например sha256:abc123…</summary>
        public string Digest { get; set; } = "";
        public string SizeText => Size <= 0 ? "" : (Size / 1024.0 / 1024.0).ToString("0.0") + " МБ";
    }

    public sealed class ReleaseInfo
    {
        public string Tag { get; set; } = "";
        public string Title { get; set; } = "";
        public DateTime? PublishedAt { get; set; }
        public string Body { get; set; } = "";
        public string HtmlUrl { get; set; } = "";
        public bool Prerelease { get; set; }
        public List<ReleaseAsset> Assets { get; set; } = new();

        public string PublishedText => PublishedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm") ?? "неизвестно";
        public string AssetsText => Assets.Count == 0 ? "" : string.Join(" · ", Assets.Select(a => a.Name));
    }

    public sealed class ProgressInfo
    {
        public double Percent { get; init; }
        public string Status { get; init; } = "";
        public bool IsIndeterminate => Percent < 0;
    }

    public sealed class EngineUpdateResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
        public int UpdatedFiles { get; init; }
        public int SkippedFiles { get; init; }
        public string Version { get; init; } = "";
        public string PreviousVersion { get; init; } = "";
        public bool IntegrityVerified { get; init; }
        public bool BackupCreated { get; init; }
        public int BackupFileCount { get; init; }
        public string BackupRoot { get; init; } = "";
        public bool FilesRestoredAfterFailure { get; init; }

        /// <summary>
        /// Нефатальные предупреждения: например, файлы драйвера WinDivert были заблокированы
        /// ядром и пропущены — их замена требует перезагрузки Windows.
        /// </summary>
        public List<string> Warnings { get; init; } = new();
    }

    public sealed class HostsCheckResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
        public bool NeedsUpdate { get; init; }
        public string TempFile { get; init; } = "";
        public int LineCount { get; init; }
    }

    /// <summary>Сведения о сохранённой версии файлов движка для ручного отката.</summary>
    public sealed class EngineBackupInfo
    {
        public string BackupRoot { get; set; } = "";
        public string EngineRoot { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public string PreviousVersion { get; set; } = "";
        public string InstalledVersion { get; set; } = "";
        public bool HadVersionMarker { get; set; }
        public string PreviousMarker { get; set; } = "";
        public List<string> ExistingFiles { get; set; } = new();
        public List<string> NewFiles { get; set; } = new();

        public string CreatedAtText => CreatedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
        public string DisplayText => $"{PreviousVersion} → {InstalledVersion} · {CreatedAtText}";
    }

    public sealed class EngineRollbackResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = "";
        public int RestoredFiles { get; init; }
        public int RemovedNewFiles { get; init; }
        public string RestoredVersion { get; init; } = "";
    }

    /// <summary>
    /// Работа с движком zapret: скачивание релизов с Flowseal/zapret-discord-youtube,
    /// обновление с сохранением пользовательских списков, обновление ipset и hosts.
    /// </summary>
    public static class EngineService
    {
        public const string Owner = "Flowseal";
        public const string Repository = "zapret-discord-youtube";
        public const string RepoUrl = "https://github.com/Flowseal/zapret-discord-youtube";

        private const string ApiReleases = "https://api.github.com/repos/" + Owner + "/" + Repository + "/releases";
        private const string RawBase = "https://raw.githubusercontent.com/" + Owner + "/" + Repository + "/main/.service/";
        // Живые зеркала (v2.2.0): raw.fastgit.org, hub.fastgit.xyz, download.fastgit.org и ghproxy.com
        // закрыты с 2023-го — каждое мёртвое зеркало съедало таймаут перед рабочей попыткой.
        public static readonly (string Prefix, string Name)[] GitHubProxies = new[]
        {
            ("https://ghproxy.net/", "ghproxy.net"),
            ("https://gh-proxy.com/", "gh-proxy.com"),
            ("https://ghfast.top/", "ghfast.top"),
            ("https://github.moeyy.xyz/", "moeyy.xyz")
        };
        private static IEnumerable<string> GetMirrorsFor(string primaryUrl)
        {
            // primary already raw.githubusercontent — генерим зеркала для version/ipset/hosts и списков
            if (primaryUrl.Contains("raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/"))
            {
                var tail = primaryUrl.Split("zapret-discord-youtube/main/")[1];
                yield return primaryUrl;
                yield return "https://cdn.jsdelivr.net/gh/Flowseal/zapret-discord-youtube@main/" + tail;
                foreach (var (prefix, _) in GitHubProxies)
                    yield return prefix + primaryUrl;
            }
            else if (primaryUrl.Contains("github.com/Flowseal/zapret-discord-youtube/releases/download/"))
            {
                yield return primaryUrl;
                foreach (var (prefix, _) in GitHubProxies)
                    yield return prefix + primaryUrl;
            }
            else
            {
                yield return primaryUrl;
            }
        }

        public static string VersionUrl => RawBase + "version.txt";
        public static string IpsetUrl => RawBase + "ipset-service.txt";
        public static string HostsUrl => RawBase + "hosts";

        private sealed class EngineFileBackup
        {
            public string BackupRoot { get; init; } = "";
            public List<string> ExistingFiles { get; } = new();
            public List<string> NewFiles { get; } = new();
        }

        private static readonly HttpClient Http = CreateClient();
        private static readonly JsonSerializerOptions BackupJsonOptions = new()
        {
            WriteIndented = true
        };

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ZapretGUI", "1.0"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        // ---------------------------------------------------------------- статус

        /// <summary>Версия установленного движка: маркер GUI, service.bat, version.txt, winws.exe или готовность файлов.</summary>
        public static string ReadVersion(string engineRoot)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(engineRoot) || !Directory.Exists(engineRoot)) return "";

                var marker = AppPaths.VersionMarker(engineRoot);
                if (File.Exists(marker))
                {
                    var v = File.ReadAllText(marker).Trim();
                    if (v.Length > 0) return v;
                }

                var versionTxt = Path.Combine(engineRoot, "version.txt");
                if (File.Exists(versionTxt))
                {
                    var v = File.ReadAllText(versionTxt).Trim();
                    if (v.Length > 0) return v;
                }

                var serviceVersionTxt = Path.Combine(engineRoot, ".service", "version.txt");
                if (File.Exists(serviceVersionTxt))
                {
                    var v = File.ReadAllText(serviceVersionTxt).Trim();
                    if (v.Length > 0) return v;
                }

                var docsVersionTxt = Path.Combine(engineRoot, "docs", "version.txt");
                if (File.Exists(docsVersionTxt))
                {
                    var v = File.ReadAllText(docsVersionTxt).Trim();
                    if (v.Length > 0) return v;
                }

                var serviceBat = Path.Combine(engineRoot, "service.bat");
                if (File.Exists(serviceBat))
                {
                    var match = Regex.Match(File.ReadAllText(serviceBat), @"(?:LOCAL_VERSION|VERSION)\s*=\s*""?([^""\r\n]+)""?", RegexOptions.IgnoreCase);
                    if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value)) return match.Groups[1].Value.Trim();
                }

                var blockcheck = Path.Combine(engineRoot, "blockcheck.sh");
                if (File.Exists(blockcheck))
                {
                    var match = Regex.Match(File.ReadAllText(blockcheck), @"(?:LOCAL_VERSION|VERSION)\s*=\s*""?([^""\r\n]+)""?", RegexOptions.IgnoreCase);
                    if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value)) return match.Groups[1].Value.Trim();
                }

                var winws = GetWinwsExecutablePath(engineRoot);
                if (!File.Exists(winws)) winws = Path.Combine(engineRoot, "winws.exe");
                if (File.Exists(winws))
                {
                    try
                    {
                        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(winws);
                        var fv = info.ProductVersion ?? info.FileVersion;
                        if (!string.IsNullOrWhiteSpace(fv) && fv != "0.0.0.0") return fv.Split('+')[0].Trim();
                    }
                    catch { }
                }

                if (IsEngineReady(engineRoot)) return "установлен";
            }
            catch { }
            return "";
        }

        public static void WriteVersion(string engineRoot, string version)
        {
            try
            {
                Directory.CreateDirectory(engineRoot);
                File.WriteAllText(AppPaths.VersionMarker(engineRoot), version.Trim());
            }
            catch (Exception ex) { AppLog.Warn("Не удалось сохранить версию движка: " + ex.Message); }
        }

        /// <summary>Исполняемый файл движка: zapret 1.x использует winws.exe, 2.x — winws2.exe.</summary>
        public static string GetWinwsExecutablePath(string engineRoot)
        {
            var bin = Path.Combine(engineRoot ?? "", "bin");
            var zapret2 = Path.Combine(bin, "winws2.exe");
            if (File.Exists(zapret2)) return zapret2;
            var legacy = Path.Combine(bin, "winws.exe");
            if (File.Exists(legacy)) return legacy;
            return zapret2;
        }

        public static bool HasWinwsExecutable(string engineRoot)
            => File.Exists(Path.Combine(engineRoot ?? "", "bin", "winws2.exe"))
               || File.Exists(Path.Combine(engineRoot ?? "", "bin", "winws.exe"));

        public static bool IsEngineReady(string engineRoot)
            => HasWinwsExecutable(engineRoot)
               && File.Exists(Path.Combine(engineRoot, "bin", "WinDivert64.sys"));

        // ---------------------------------------------------------------- релизы

        /// <summary>Список релизов с GitHub. При ошибке пробует ghproxy-зеркало и fallback на version.txt. При ошибке возвращает пустой список.</summary>
        public static async Task<List<ReleaseInfo>> GetReleasesAsync(CancellationToken ct = default)
        {
            var list = new List<ReleaseInfo>();
            var apiUrls = new[] { ApiReleases + "?per_page=20", "https://ghproxy.com/" + ApiReleases + "?per_page=20" };
            foreach (var apiUrl in apiUrls)
            {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await Http.GetAsync(apiUrl, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    AppLog.Warn($"GitHub API {apiUrl} вернул {(int)response.StatusCode}. Пробую зеркало/резерв.");
                    continue;
                }

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;

                    var release = new ReleaseInfo
                    {
                        Tag = GetString(item, "tag_name"),
                        Title = GetString(item, "name"),
                        HtmlUrl = GetString(item, "html_url"),
                        Body = GetString(item, "body"),
                        Prerelease = item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()
                    };

                    if (item.TryGetProperty("published_at", out var published) &&
                        DateTime.TryParse(published.GetString(), out var dt))
                        release.PublishedAt = dt;

                    if (item.TryGetProperty("assets", out var assets))
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            release.Assets.Add(new ReleaseAsset
                            {
                                Name = GetString(asset, "name"),
                                Size = asset.TryGetProperty("size", out var size) ? size.GetInt64() : 0,
                                DownloadUrl = GetString(asset, "browser_download_url"),
                                Digest = GetString(asset, "digest")
                            });
                        }
                    }

                    list.Add(release);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Не удалось получить список релизов с {apiUrl}: " + ex.Message);
                continue;
            }
                if (list.Count > 0) return list;
            }
            if (list.Count == 0) AppLog.Warn("Не удалось получить список релизов ни с одного зеркала: " + string.Join(", ", apiUrls));
            return list;
        }

        /// <summary>Последний релиз с учётом канала. Если API недоступен — только номер версии.</summary>
        public static async Task<ReleaseInfo?> GetLatestReleaseAsync(bool includePrerelease, CancellationToken ct = default)
        {
            var releases = await GetReleasesAsync(ct).ConfigureAwait(false);
            var latest = releases.FirstOrDefault(r => includePrerelease || !r.Prerelease);
            if (latest != null) return latest;

            var version = await GetLatestVersionTextAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(version)) return null;

            return new ReleaseInfo
            {
                Tag = version,
                Title = version,
                HtmlUrl = RepoUrl + "/releases/tag/" + version
            };
        }

        /// <summary>Легкая проверка версии через .service/version.txt — пробует зеркала (raw GH → jsDelivr → FastGit → ghproxy) для обхода медленного GitHub.</summary>
        public static async Task<string?> GetLatestVersionTextAsync(CancellationToken ct = default)
        {
            foreach (var url in GetMirrorsFor(VersionUrl))
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var response = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) { AppLog.Warn($"Версия: {url} вернул {(int)response.StatusCode}"); continue; }
                    var text = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
                    if (text.Length == 0) continue;
                    if (!url.Equals(VersionUrl, StringComparison.OrdinalIgnoreCase)) AppLog.Info($"Версия получена через зеркало {url}");
                    return text;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { AppLog.Warn($"Таймаут версии с {url}, пробую зеркало"); continue; }
                catch (Exception ex) { AppLog.Warn($"Не удалось получить версию с {url}: {ex.Message}"); continue; }
            }
            AppLog.Warn("Не удалось получить версию ни с одного зеркала");
            return null;
        }

        /// <summary>Сравнение версий вида 1.10.2 и 1.9.9d (безопасно для любых форматов).</summary>
        public static int CompareVersions(string? left, string? right)
            => string.CompareOrdinal(NormalizeVersion(left), NormalizeVersion(right));

        private static string NormalizeVersion(string? version)
        {
            if (string.IsNullOrWhiteSpace(version)) return "";
            var parts = new List<string>();
            foreach (Match m in Regex.Matches(version.Trim().TrimStart('v', 'V'), @"(\d+)|([A-Za-z]+)"))
            {
                parts.Add(m.Groups[1].Success
                    ? int.Parse(m.Groups[1].Value).ToString("D6")
                    : m.Groups[2].Value.ToLowerInvariant());
            }
            return string.Join(".", parts);
        }

        // ---------------------------------------------------------------- установка

        public static ReleaseAsset? PickAsset(ReleaseInfo release)
            => release.Assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
               ?? release.Assets.FirstOrDefault(a => a.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase));

        public static async Task<EngineUpdateResult> DownloadAndInstallAsync(
            ReleaseInfo release, string engineRoot, AppSettings settings,
            IProgress<ProgressInfo>? progress = null, CancellationToken ct = default)
        {
            var asset = PickAsset(release);
            if (asset == null)
            {
                return new EngineUpdateResult
                {
                    Ok = false,
                    Message = $"В релизе {release.Tag} нет zip/tar.gz архива. Откройте страницу релиза вручную: {release.HtmlUrl}"
                };
            }

            var tempArchive = Path.Combine(AppPaths.TempDir, asset.Name);
            var tempExtract = Path.Combine(AppPaths.TempDir, "extract-" + Guid.NewGuid().ToString("N"));
            EngineFileBackup? backup = null;
            var previousVersion = ReadVersion(engineRoot);
            var versionMarker = AppPaths.VersionMarker(engineRoot);
            var hadVersionMarker = File.Exists(versionMarker);
            var previousMarker = hadVersionMarker ? File.ReadAllText(versionMarker) : "";

            try
            {
                progress?.Report(new ProgressInfo { Percent = 0, Status = "Скачивание " + asset.Name });
                await DownloadFileAsync(asset.DownloadUrl, tempArchive, asset.Size, progress, ct).ConfigureAwait(false);
                var integrityVerified = await VerifyArchiveDigestAsync(asset, tempArchive, progress, ct)
                    .ConfigureAwait(false);

                progress?.Report(new ProgressInfo { Percent = -1, Status = "Распаковка архива" });
                ExtractArchive(tempArchive, tempExtract);

                var contentRoot = ResolveContentRoot(tempExtract);
                backup = CreateEngineBackup(contentRoot, engineRoot, settings.PreserveUserDataOnUpdate);
                var ipsetModeBefore = GetIpsetMode(engineRoot);
                var gameFilterBefore = GetGameFilterMode(engineRoot);

                // Безопасная подготовка: останавливаем обход и выгружаем драйвер WinDivert
                // из ядра ДО перезаписи файлов, иначе замена WinDivert64.sys «на лету» ведёт к BSOD.
                // (Вызывающий код обычно уже вызвал BypassController.PrepareForEngineUpdateAsync —
                // здесь дублируем защиту, чтобы метод был безопасен при любом вызове.)
                progress?.Report(new ProgressInfo { Percent = -1, Status = "Останавливаю обход перед обновлением" });
                await PrepareFilesForUpdateAsync(engineRoot, ct).ConfigureAwait(false);

                progress?.Report(new ProgressInfo { Percent = -1, Status = "Обновление файлов" });
                var (updated, skipped, warnings) = CopyEngine(contentRoot, engineRoot, settings.PreserveUserDataOnUpdate);
                if (!IsEngineReady(engineRoot))
                    throw new InvalidDataException("После обновления не найдены обязательные файлы winws.exe или WinDivert64.sys");

                WriteVersion(engineRoot, release.Tag);
                settings.EngineVersion = release.Tag;
                SettingsStore.Save(settings);
                if (backup != null)
                {
                    SaveBackupManifest(backup, engineRoot, previousVersion, release.Tag,
                        hadVersionMarker, previousMarker);
                    PruneEngineBackups();
                }

                StrategyParser.EnsureUserLists(engineRoot);

                // Возвращаем прежние режимы, чтобы обновление не меняло фильтры пользователя
                if (File.Exists(Path.Combine(engineRoot, "lists", "ipset-all.txt")))
                    SetIpsetMode(engineRoot, ipsetModeBefore);
                SetGameFilterMode(engineRoot, gameFilterBefore);

                progress?.Report(new ProgressInfo { Percent = 100, Status = "Готово" });
                AppLog.Info($"Движок обновлён до {release.Tag}: обновлено {updated} файлов, сохранено {skipped}");

                var message = $"Движок обновлён до версии {release.Tag}";
                if (warnings.Count > 0)
                {
                    message += ". Внимание: " + string.Join(" ", warnings);
                    AppLog.Warn("Обновление завершено с предупреждениями: " + string.Join("; ", warnings));
                }

                return new EngineUpdateResult
                {
                    Ok = true,
                    Message = message,
                    UpdatedFiles = updated,
                    SkippedFiles = skipped,
                    Version = release.Tag,
                    PreviousVersion = previousVersion,
                    IntegrityVerified = integrityVerified,
                    BackupCreated = backup != null,
                    BackupFileCount = backup?.ExistingFiles.Count ?? 0,
                    BackupRoot = backup?.BackupRoot ?? "",
                    Warnings = warnings
                };
            }
            catch (OperationCanceledException)
            {
                var restored = RestoreEngineBackup(backup, engineRoot, versionMarker, hadVersionMarker, previousMarker);
                settings.EngineVersion = previousVersion;
                SettingsStore.Save(settings);
                return new EngineUpdateResult
                {
                    Ok = false,
                    Message = restored ? "Загрузка отменена. Предыдущие файлы движка восстановлены." : "Загрузка отменена; восстановить предыдущие файлы не удалось.",
                    PreviousVersion = previousVersion,
                    FilesRestoredAfterFailure = restored
                };
            }
            catch (Exception ex)
            {
                var restored = RestoreEngineBackup(backup, engineRoot, versionMarker, hadVersionMarker, previousMarker);
                settings.EngineVersion = previousVersion;
                SettingsStore.Save(settings);
                AppLog.Error("Ошибка обновления движка: " + ex.Message);
                return new EngineUpdateResult
                {
                    Ok = false,
                    Message = restored
                        ? "Ошибка обновления: " + ex.Message + ". Предыдущие файлы движка восстановлены."
                        : "Ошибка обновления: " + ex.Message + ". Восстановить предыдущие файлы не удалось.",
                    PreviousVersion = previousVersion,
                    FilesRestoredAfterFailure = restored
                };
            }
            finally
            {
                TryDelete(tempArchive);
                TryDeleteDirectory(tempExtract);
            }
        }

        private static EngineFileBackup CreateEngineBackup(string source, string engineRoot, bool preserveUserData)
        {
            var backup = new EngineFileBackup
            {
                BackupRoot = Path.Combine(AppPaths.BackupDir, "engine-update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"))
            };
            var ipsetMode = GetIpsetMode(engineRoot);

            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(engineRoot, relative);
                if (preserveUserData && IsUserFile(relative) && File.Exists(destination)) continue;
                if (relative.Replace('/', '\\').Equals("lists\\ipset-all.txt", StringComparison.OrdinalIgnoreCase) &&
                    ipsetMode != IpsetMode.Loaded) continue;

                if (File.Exists(destination))
                {
                    var saved = Path.Combine(backup.BackupRoot, relative);
                    AppPaths.EnsureDir(Path.GetDirectoryName(saved)!);
                    File.Copy(destination, saved, true);
                    backup.ExistingFiles.Add(relative);
                }
                else
                {
                    backup.NewFiles.Add(relative);
                }
            }

            return backup;
        }

        private static bool RestoreEngineBackup(EngineFileBackup? backup, string engineRoot,
            string versionMarker, bool hadVersionMarker, string previousMarker)
        {
            if (backup == null) return true;
            var ok = true;
            try
            {
                foreach (var relative in backup.ExistingFiles)
                {
                    var saved = Path.Combine(backup.BackupRoot, relative);
                    var destination = Path.Combine(engineRoot, relative);
                    if (!File.Exists(saved)) { ok = false; continue; }
                    AppPaths.EnsureDir(Path.GetDirectoryName(destination)!);
                    File.Copy(saved, destination, true);
                }

                foreach (var relative in backup.NewFiles)
                {
                    var destination = Path.Combine(engineRoot, relative);
                    if (File.Exists(destination)) File.Delete(destination);
                }

                if (hadVersionMarker) File.WriteAllText(versionMarker, previousMarker);
                else TryDelete(versionMarker);
            }
            catch (Exception ex)
            {
                ok = false;
                AppLog.Error("Не удалось откатить обновление движка: " + ex.Message);
            }
            finally
            {
                if (ok) TryDeleteDirectory(backup.BackupRoot);
                else AppLog.Warn("Резервная копия не удалена: " + backup.BackupRoot);
            }
            return ok;
        }

        private static void SaveBackupManifest(EngineFileBackup backup, string engineRoot,
            string previousVersion, string installedVersion, bool hadVersionMarker, string previousMarker)
        {
            var info = new EngineBackupInfo
            {
                BackupRoot = backup.BackupRoot,
                EngineRoot = engineRoot,
                CreatedAtUtc = DateTime.UtcNow,
                PreviousVersion = previousVersion,
                InstalledVersion = installedVersion,
                HadVersionMarker = hadVersionMarker,
                PreviousMarker = previousMarker,
                ExistingFiles = backup.ExistingFiles.ToList(),
                NewFiles = backup.NewFiles.ToList()
            };
            AppPaths.EnsureDir(backup.BackupRoot);
            File.WriteAllText(Path.Combine(backup.BackupRoot, "manifest.json"),
                JsonSerializer.Serialize(info, BackupJsonOptions));
        }

        public static List<EngineBackupInfo> GetAvailableBackups(string engineRoot)
        {
            var result = new List<EngineBackupInfo>();
            try
            {
                if (!Directory.Exists(AppPaths.BackupDir)) return result;
                foreach (var directory in Directory.GetDirectories(AppPaths.BackupDir, "engine-update-*"))
                {
                    var manifest = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(manifest)) continue;
                    var info = JsonSerializer.Deserialize<EngineBackupInfo>(File.ReadAllText(manifest), BackupJsonOptions);
                    if (info == null || !string.Equals(info.EngineRoot, engineRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    info.BackupRoot = directory;
                    result.Add(info);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Не удалось прочитать резервные копии движка: " + ex.Message);
            }
            return result.OrderByDescending(info => info.CreatedAtUtc).ToList();
        }

        /// <summary>Удаляет только самые старые копии обновлений, оставляя три последние.</summary>
        private static void PruneEngineBackups()
        {
            try
            {
                var directories = new List<(string Directory, EngineBackupInfo Info)>();
                if (Directory.Exists(AppPaths.BackupDir))
                {
                    foreach (var directory in Directory.GetDirectories(AppPaths.BackupDir, "engine-update-*"))
                    {
                        var info = TryReadBackupManifest(directory);
                        if (info != null) directories.Add((directory, info));
                    }
                }

                foreach (var item in directories.OrderByDescending(item => item.Info.CreatedAtUtc).Skip(3))
                    TryDeleteDirectory(item.Directory);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Не удалось ограничить число резервных копий движка: " + ex.Message);
            }
        }

        private static EngineBackupInfo? TryReadBackupManifest(string directory)
        {
            try
            {
                var path = Path.Combine(directory, "manifest.json");
                if (!File.Exists(path)) return null;
                var info = JsonSerializer.Deserialize<EngineBackupInfo>(File.ReadAllText(path), BackupJsonOptions);
                if (info != null) info.BackupRoot = directory;
                return info;
            }
            catch { return null; }
        }

        /// <summary>
        /// Возвращает движок к состоянию до выбранного обновления. Пользовательские файлы,
        /// которых не было в резервной копии, не удаляются и не перезаписываются.
        /// </summary>
        public static EngineRollbackResult RollbackEngine(EngineBackupInfo backup, string engineRoot)
        {
            try
            {
                if (backup == null || string.IsNullOrWhiteSpace(backup.BackupRoot) ||
                    !Directory.Exists(backup.BackupRoot))
                    return new EngineRollbackResult { Message = "Резервная копия движка не найдена" };
                if (!string.IsNullOrWhiteSpace(backup.EngineRoot) &&
                    !string.Equals(backup.EngineRoot, engineRoot, StringComparison.OrdinalIgnoreCase))
                    return new EngineRollbackResult { Message = "Резервная копия относится к другой папке движка" };

                var restoredFiles = 0;
                var removedNewFiles = 0;
                foreach (var relative in backup.ExistingFiles)
                {
                    var saved = SafeBackupPath(backup.BackupRoot, relative);
                    var destination = SafeBackupPath(engineRoot, relative);
                    if (!File.Exists(saved))
                        return new EngineRollbackResult { Message = "В резервной копии отсутствует файл " + relative };
                    AppPaths.EnsureDir(Path.GetDirectoryName(destination)!);
                    File.Copy(saved, destination, true);
                    restoredFiles++;
                }

                foreach (var relative in backup.NewFiles)
                {
                    var destination = SafeBackupPath(engineRoot, relative);
                    if (File.Exists(destination))
                    {
                        File.Delete(destination);
                        removedNewFiles++;
                    }
                }

                var marker = AppPaths.VersionMarker(engineRoot);
                if (backup.HadVersionMarker) File.WriteAllText(marker, backup.PreviousMarker);
                else TryDelete(marker);

                AppLog.Info($"Выполнен ручной откат движка с {backup.InstalledVersion} к {backup.PreviousVersion}");
                return new EngineRollbackResult
                {
                    Ok = true,
                    Message = string.IsNullOrWhiteSpace(backup.PreviousVersion)
                        ? "Движок возвращён к предыдущему состоянию"
                        : $"Движок возвращён к версии {backup.PreviousVersion}",
                    RestoredFiles = restoredFiles,
                    RemovedNewFiles = removedNewFiles,
                    RestoredVersion = backup.PreviousVersion
                };
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось выполнить ручной откат движка: " + ex.Message);
                return new EngineRollbackResult { Message = "Не удалось выполнить откат: " + ex.Message };
            }
        }

        private static string SafeBackupPath(string root, string relative)
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Некорректный путь в резервной копии: " + relative);
            return full;
        }

        private static async Task<bool> VerifyArchiveDigestAsync(ReleaseAsset asset, string archivePath,
            IProgress<ProgressInfo>? progress, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(asset.Digest))
            {
                progress?.Report(new ProgressInfo { Percent = -1, Status = "GitHub не предоставил SHA-256 — установка отменена" });
                throw new InvalidDataException("GitHub не предоставил SHA-256 для архива; установка отменена");
            }

            var expected = asset.Digest.Trim();
            var separator = expected.IndexOf(':');
            if (separator >= 0) expected = expected[(separator + 1)..];
            expected = expected.Trim().ToLowerInvariant();
            if (expected.Length != 64 || expected.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("GitHub вернул некорректный SHA-256 архива");

            progress?.Report(new ProgressInfo { Percent = -1, Status = "Проверяю SHA-256 архива" });
            await using var stream = File.OpenRead(archivePath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false))
                .ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 архива не совпадает с GitHub; установка отменена");
            return true;
        }

        private static async Task DownloadFileAsync(string url, string destination, long expectedSize,
            IProgress<ProgressInfo>? progress, CancellationToken ct)
        {
            Exception? lastEx = null;
            foreach (var tryUrl in GetMirrorsFor(url))
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    // Даём больше времени на медленный GitHub — 10 мин уже у HttpClient, но на попытку зеркала меньше
                    cts.CancelAfter(TimeSpan.FromMinutes(4));
                    using var response = await Http.GetAsync(tryUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? expectedSize;
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = File.Create(destination);

            var buffer = new byte[128 * 1024];
            long received = 0;
            int read;

            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                if (progress != null && total > 0)
                {
                    var percent = received * 100.0 / total;
                    progress.Report(new ProgressInfo
                    {
                        Percent = percent,
                        Status = $"Скачано {received / 1024.0 / 1024.0:0.0} из {total / 1024.0 / 1024.0:0.0} МБ"
                    });
                }
            }

            if (expectedSize > 0 && received != expectedSize)
                    throw new InvalidDataException($"Размер архива не совпадает: получено {received}, ожидалось {expectedSize} байт");
                    // Успешная закачка — выходим из цикла зеркал
                    return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lastEx = new TimeoutException($"Таймаут закачки с {tryUrl}");
                    AppLog.Warn($"Таймаут закачки {tryUrl}, пробую зеркало");
                    TryDelete(destination);
                    continue;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    AppLog.Warn($"Не удалось скачать с {tryUrl}: {ex.Message}");
                    TryDelete(destination);
                    // Небольшая пауза перед зеркалом, чтобы не ддосить
                    try { await Task.Delay(600, ct); } catch {}
                    continue;
                }
            }
            throw lastEx ?? new InvalidDataException($"Не удалось скачать ни с одного зеркала: {url}");
        }

        public static void ExtractArchive(string archivePath, string targetDirectory)
        {
            Directory.CreateDirectory(targetDirectory);

            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(archivePath, targetDirectory, overwriteFiles: true);
                return;
            }

            if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            {
                using var file = File.OpenRead(archivePath);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                TarFile.ExtractToDirectory(gzip, targetDirectory, overwriteFiles: true);
                return;
            }

            throw new NotSupportedException("Неподдерживаемый формат архива: " + Path.GetFileName(archivePath));
        }

        /// <summary>В архивах Flowseal всё лежит в подпапке вида zapret-discord-youtube-1.10.x.</summary>
        private static string ResolveContentRoot(string extractedDirectory)
        {
            try
            {
                if (HasWinwsExecutable(extractedDirectory))
                    return extractedDirectory;

                var dirs = Directory.GetDirectories(extractedDirectory)
                    .Where(d => !Path.GetFileName(d).StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase))
                    .ToArray();

                if (dirs.Length == 1 && (HasWinwsExecutable(dirs[0]) || Directory.Exists(Path.Combine(dirs[0], "bin"))))
                    return dirs[0];

                foreach (var dir in dirs)
                {
                    if (HasWinwsExecutable(dir))
                        return dir;
                }
            }
            catch { }
            return extractedDirectory;
        }

        /// <summary>
        /// Внутренняя защита перед перезаписью файлов: завершает winws.exe, останавливает
        /// службы zapret/WinDivert/WinDivert14 и ждёт выгрузки драйвера из ядра Windows.
        /// </summary>
        private static async Task PrepareFilesForUpdateAsync(string engineRoot, CancellationToken ct)
        {
            try
            {
                if (Shell.IsZapretProcessRunning())
                {
                    AppLog.Info("Завершаю процесс движка перед обновлением файлов…");
                    Shell.KillZapretProcesses();
                    await Shell.WaitForAsync(() => !Shell.IsZapretProcessRunning(), 8000).ConfigureAwait(false);
                }

                await WinServices.StopForEngineUpdateAsync().ConfigureAwait(false);
                await WinServices.WaitForDriverUnloadAsync(engineRoot).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Подготовка не должна ронять всё обновление: CopyEngine дополнительно
                // пропустит заблокированные файлы с предупреждением вместо падения.
                AppLog.Warn("Не удалось полностью подготовить файлы к обновлению: " + ex.Message);
            }
        }

        private static (int Updated, int Skipped, List<string> Warnings) CopyEngine(
            string source, string engineRoot, bool preserveUserData)
        {
            var result = EngineFileUpdater.Copy(
                source,
                engineRoot,
                preserveUserData,
                IsUserFile,
                IsDriverFile,
                () => GetIpsetMode(engineRoot),
                WinServices.IsFileLocked);
            return (result.UpdatedFiles, result.SkippedFiles, result.Warnings);
        }

        /// <summary>Файлы ядерного драйвера WinDivert — их замена при загруженном драйвере опасна.</summary>
        private static bool IsDriverFile(string relativePath)
        {
            var name = Path.GetFileName(relativePath);
            return name.Equals("WinDivert64.sys", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("WinDivert32.sys", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("WinDivert.dll", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUserFile(string relativePath)
        {
            var normalized = relativePath.Replace('/', '\\');
            if (normalized.EndsWith("-user.txt", StringComparison.OrdinalIgnoreCase)) return true;
            var preserved = new[]
            {
                "utils\\game_filter.enabled",
                "utils\\youtube_ws.enabled",
                "utils\\check_updates.enabled",
                "lists\\ipset-all.txt",
                "lists\\ipset-all.txt.backup"
            };
            return preserved.Any(p => normalized.Equals(p, StringComparison.OrdinalIgnoreCase));
        }

        // ---------------------------------------------------------------- списки и hosts

        public static async Task<bool> UpdateIpsetAsync(string engineRoot, IProgress<ProgressInfo>? progress = null, CancellationToken ct = default)
        {
            string? text = null;
            foreach (var u in GetMirrorsFor(IpsetUrl))
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    progress?.Report(new ProgressInfo { Percent = -1, Status = $"Загрузка ipset-all.txt ({new Uri(u).Host})…" });
                    text = await Http.GetStringAsync(u, cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text)) { if (!u.Equals(IpsetUrl, StringComparison.OrdinalIgnoreCase)) AppLog.Info($"ipset получен через зеркало {u}"); break; }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { AppLog.Warn($"Таймаут ipset {u}"); continue; }
                catch (Exception ex) { AppLog.Warn($"ipset {u}: {ex.Message}"); continue; }
            }
            try
            {
                if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Пустой ответ от всех зеркал");
                if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Пустой ответ сервера");

                var lists = Path.Combine(engineRoot, "lists");
                AppPaths.EnsureDir(lists);
                var mode = GetIpsetMode(engineRoot);

                if (mode == IpsetMode.None)
                {
                    File.WriteAllText(Path.Combine(lists, "ipset-all.txt.backup"), text);
                    AppLog.Info("Список ipset обновлён (сохранён как backup, активен режим none)");
                }
                else if (mode == IpsetMode.Any)
                {
                    File.WriteAllText(Path.Combine(lists, "ipset-all.txt.backup"), text);
                    AppLog.Info("Список ipset обновлён (сохранён как backup, активен режим any)");
                }
                else
                {
                    File.WriteAllText(Path.Combine(lists, "ipset-all.txt"), text);
                    AppLog.Info("Список ipset-all.txt обновлён");
                }

                progress?.Report(new ProgressInfo { Percent = 100, Status = "Готово" });
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось обновить список ipset: " + ex.Message);
                return false;
            }
        }

        /// <summary>Проверяет, актуален ли hosts — пробует зеркала для медленного GitHub.</summary>
        public static async Task<HostsCheckResult> CheckHostsAsync(CancellationToken ct = default)
        {
            string? text = null;
            string? usedUrl = null;
            foreach (var baseUrl in GetMirrorsFor(HostsUrl))
            {
                var url = baseUrl + "?t=" + DateTime.Now.Ticks;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    text = await Http.GetStringAsync(url, cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text)) { usedUrl = url; if (!baseUrl.Equals(HostsUrl, StringComparison.OrdinalIgnoreCase)) AppLog.Info($"hosts получен через зеркало {baseUrl}"); break; }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { AppLog.Warn($"Таймаут hosts {url}"); continue; }
                catch (Exception ex) { AppLog.Warn($"hosts {url}: {ex.Message}"); continue; }
            }
            try
            {
                if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Пустой ответ от зеркал hosts");
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
                if (lines.Count == 0) return new HostsCheckResult { Ok = false, Message = "Пустой файл hosts из репозитория" };

                var tempFile = Path.Combine(AppPaths.TempDir, "hosts.github");
                File.WriteAllText(tempFile, text, new UTF8Encoding(false));

                var systemHosts = ReadSystemHosts();
                var first = lines.First();
                var last = lines.Last();
                var needsUpdate = !systemHosts.Any(l => l.Trim() == first.Trim())
                                  || !systemHosts.Any(l => l.Trim() == last.Trim());

                return new HostsCheckResult
                {
                    Ok = true,
                    NeedsUpdate = needsUpdate,
                    TempFile = tempFile,
                    LineCount = lines.Count,
                    Message = needsUpdate
                        ? "Файл hosts требует обновления (нет строк из репозитория)"
                        : "Файл hosts актуален"
                };
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось проверить hosts: " + ex.Message);
                return new HostsCheckResult { Ok = false, Message = "Ошибка проверки hosts: " + ex.Message };
            }
        }

        public static string SystemHostsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");

        public static List<string> ReadSystemHosts()
        {
            try
            {
                return File.Exists(SystemHostsPath)
                    ? File.ReadAllLines(SystemHostsPath).ToList()
                    : new List<string>();
            }
            catch (Exception ex)
            {
                AppLog.Warn("Не удалось прочитать файл hosts: " + ex.Message);
                return new List<string>();
            }
        }

        /// <summary>
        /// Безопасно объединяет пользовательский hosts с блоком приложения.
        /// Открытая чистая функция позволяет проверить сохранение пользовательских строк
        /// без записи реального системного файла.
        /// </summary>
        public static List<string> MergeHosts(IReadOnlyList<string> current, IReadOnlyList<string> downloaded)
        {
            const string begin = "# ==== Zapret GUI (Flowseal/zapret-discord-youtube) begin ====";
            const string end = "# ==== Zapret GUI (Flowseal/zapret-discord-youtube) end ====";
            var newLines = downloaded.Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
            var newLineSet = new HashSet<string>(newLines.Select(line => line.Trim()), StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            var insideBlock = false;

            foreach (var line in current)
            {
                var trimmed = line.Trim();
                if (trimmed.Equals(begin, StringComparison.OrdinalIgnoreCase)) { insideBlock = true; continue; }
                if (trimmed.Equals(end, StringComparison.OrdinalIgnoreCase)) { insideBlock = false; continue; }
                if (insideBlock || newLineSet.Contains(trimmed)) continue;
                result.Add(line);
            }

            while (result.Count > 0 && string.IsNullOrWhiteSpace(result[^1])) result.RemoveAt(result.Count - 1);
            result.Add("");
            result.Add(begin);
            result.AddRange(newLines);
            result.Add(end);
            return result;
        }

        /// <summary>Применяет скачанный hosts: делает копию, удаляет старый блок zapret и добавляет новый.</summary>
        public static (bool Ok, string Message) ApplyHosts(string downloadedFile)
        {

            try
            {
                if (!File.Exists(downloadedFile))
                    return (false, "Файл hosts из репозитория не найден");

                var newLines = File.ReadAllLines(downloadedFile)
                    .Where(l => l.Trim().Length > 0)
                    .ToList();

                var current = ReadSystemHosts();
                var backup = Path.Combine(AppPaths.BackupDir, $"hosts-{DateTime.Now:yyyyMMdd-HHmmss}.bak");
                File.WriteAllLines(backup, current, new UTF8Encoding(false));

                var result = MergeHosts(current, newLines);

                File.WriteAllLines(SystemHostsPath, result, new UTF8Encoding(false));
                AppLog.Info($"Файл hosts обновлён, копия сохранена: {backup}");
                return (true, $"Файл hosts обновлён ({newLines.Count} строк). Копия: {Path.GetFileName(backup)}");
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось обновить hosts: " + ex.Message);
                return (false, "Не удалось обновить hosts: " + ex.Message + " (нужны права администратора)");
            }
        }

        // ---------------------------------------------------------------- режимы ipset / game filter

        public static IpsetMode GetIpsetMode(string engineRoot)
        {
            try
            {
                var file = Path.Combine(engineRoot, "lists", "ipset-all.txt");
                if (!File.Exists(file)) return IpsetMode.Loaded;

                var lines = File.ReadAllLines(file);
                if (lines.Length == 0) return IpsetMode.Any;
                if (lines.Any(l => l.Contains("203.0.113.113/32"))) return IpsetMode.None;
                return IpsetMode.Loaded;
            }
            catch { return IpsetMode.Loaded; }
        }

        /// <summary>Переключение режима ipset (none/loaded/any) — логика как в ipset_switch из service.bat.</summary>
        public static bool SetIpsetMode(string engineRoot, IpsetMode target)
        {
            try
            {
                var listFile = Path.Combine(engineRoot, "lists", "ipset-all.txt");
                var backupFile = listFile + ".backup";
                AppPaths.EnsureDir(Path.GetDirectoryName(listFile)!);

                var current = GetIpsetMode(engineRoot);
                if (current == target) return true;

                if (current == IpsetMode.Loaded && File.Exists(listFile))
                {
                    if (File.Exists(backupFile)) File.Delete(backupFile);
                    File.Move(listFile, backupFile);
                }

                switch (target)
                {
                    case IpsetMode.None:
                        File.WriteAllText(listFile, "203.0.113.113/32" + Environment.NewLine);
                        break;
                    case IpsetMode.Any:
                        File.WriteAllText(listFile, "");
                        break;
                    case IpsetMode.Loaded:
                        if (!File.Exists(backupFile))
                        {
                            AppLog.Warn("Нет резервной копии списка ipset — сначала обновите список из репозитория");
                            return false;
                        }
                        if (File.Exists(listFile)) File.Delete(listFile);
                        File.Move(backupFile, listFile);
                        break;
                }

                AppLog.Info("Режим ipset переключён: " + target);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Не удалось переключить режим ipset: " + ex.Message);
                return false;
            }
        }

        public static GameFilterMode GetGameFilterMode(string engineRoot)
        {
            try
            {
                var file = Path.Combine(engineRoot, "utils", "game_filter.enabled");
                if (!File.Exists(file)) return GameFilterMode.Disabled;

                var text = File.ReadAllText(file).Trim().ToLowerInvariant();
                return text switch
                {
                    "all" => GameFilterMode.TcpAndUdp,
                    "tcp" => GameFilterMode.TcpOnly,
                    "udp" => GameFilterMode.UdpOnly,
                    _ => GameFilterMode.TcpAndUdp
                };
            }
            catch { return GameFilterMode.Disabled; }
        }

        public static void SetGameFilterMode(string engineRoot, GameFilterMode mode)
        {
            try
            {
                var dir = Path.Combine(engineRoot, "utils");
                AppPaths.EnsureDir(dir);
                var file = Path.Combine(dir, "game_filter.enabled");

                if (mode == GameFilterMode.Disabled)
                {
                    if (File.Exists(file)) File.Delete(file);
                    return;
                }

                var text = mode switch
                {
                    GameFilterMode.TcpOnly => "tcp",
                    GameFilterMode.UdpOnly => "udp",
                    _ => "all"
                };
                File.WriteAllText(file, text);
            }
            catch (Exception ex) { AppLog.Warn("Не удалось изменить режим игрового фильтра: " + ex.Message); }
        }

        /// <summary>Флаг utils\check_updates.enabled используется .bat-файлами (легаси-поведение).</summary>
        public static bool GetBatAutoUpdateFlag(string engineRoot)
            => File.Exists(Path.Combine(engineRoot, "utils", "check_updates.enabled"));

        public static void SetBatAutoUpdateFlag(string engineRoot, bool enabled)
        {
            try
            {
                var dir = Path.Combine(engineRoot, "utils");
                AppPaths.EnsureDir(dir);
                var file = Path.Combine(dir, "check_updates.enabled");
                if (enabled) File.WriteAllText(file, "ENABLED" + Environment.NewLine);
                else if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception ex) { AppLog.Warn("Не удалось изменить флаг авто-обновления: " + ex.Message); }
        }

        // ---------------------------------------------------------------- утилиты

        private static string GetString(JsonElement element, string property)
            => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";

        private static void TryCopy(string source, string destination)
        {
            try
            {
                AppPaths.EnsureDir(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, true);
            }
            catch { }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        public static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        /// <summary>Размер папки кэша Discord (для кнопки очистки в диагностике).</summary>
        public static long GetDiscordCacheSize()
        {
            try
            {
                var (totalBytes, _, _) = DiscordNetworkCleaner.GetDetailedCacheStatus();
                return totalBytes;
            }
            catch { return 0; }
        }

        public static (bool Ok, string Message) ClearDiscordCache()
        {
            try
            {
                var summary = DiscordNetworkCleaner.CleanAsync(new DiscordCleanOptions
                {
                    CloseDiscordProcesses = true,
                    ResetNetworkStack = true
                }).GetAwaiter().GetResult();

                return (summary.Ok, summary.Message);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось очистить кэш Discord: " + ex.Message);
            }
        }
    }
}
