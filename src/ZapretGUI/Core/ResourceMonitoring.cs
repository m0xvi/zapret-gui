using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGui.Core
{
    /// <summary>Ресурс, который пользователь хочет видеть в фоне.</summary>
    public sealed class MonitorTarget : INotifyPropertyChanged
    {
        private bool _enabled = true;
        private string _name = "";
        private string _url = "";

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }

        public string Url
        {
            get => _url;
            set
            {
                if (_url == value) return;
                _url = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Url)));
            }
        }

        public string Host { get; set; } = "";
        public int Port { get; set; } = 443;
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
            }
        }

        public bool IsBuiltIn { get; set; }
        public bool IsGame { get; set; }

        private string _lastStatusText = "";
        public string LastStatusText { get => _lastStatusText; set { if (_lastStatusText != value) { _lastStatusText = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastStatusText))); } } }

        private string _lastStatusKey = "Info";
        public string LastStatusKey { get => _lastStatusKey; set { if (_lastStatusKey != value) { _lastStatusKey = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastStatusKey))); } } }

        private string _lastDetails = "";
        public string LastDetails { get => _lastDetails; set { if (_lastDetails != value) { _lastDetails = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastDetails))); } } }

        public event PropertyChangedEventHandler? PropertyChanged;

        public static bool TryCreate(string input, string? name, out MonitorTarget? target, out string error)
        {
            target = null;
            error = "";
            var text = (input ?? "").Trim();
            if (text.Length == 0)
            {
                error = "Введите URL или домен";
                return false;
            }

            if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "Нужен корректный URL, например https://discord.com";
                return false;
            }

            target = new MonitorTarget
            {
                Name = string.IsNullOrWhiteSpace(name) ? uri.Host : name.Trim(),
                Url = uri.ToString(),
                Host = uri.Host,
                Port = uri.Port > 0 ? uri.Port : uri.Scheme == Uri.UriSchemeHttp ? 80 : 443,
                IsBuiltIn = false
            };
            return true;
        }

        public static MonitorTarget CreateBuiltIn(string name, string url)
        {
            TryCreate(url, name, out var target, out _);
            if (target != null)
            {
                target.IsBuiltIn = true;
                return target;
            }
            return new MonitorTarget { Name = name, Url = url, Host = new Uri(url).Host, IsBuiltIn = true };
        }
    }

    public enum ResourceResultKind
    {
        Available,
        Timeout,
        DnsError,
        TcpError,
        TlsError,
        HttpError,
        Unknown
    }

    public enum ResourceDiagnosisKind
    {
        Available,
        BypassHelps,
        StrategyBreaks,
        ProviderOrServerIssue,
        Unknown
    }

    public sealed class ResourceProbeResult
    {
        public MonitorTarget Target { get; init; } = new();
        public bool Ok { get; init; }
        public long Milliseconds { get; init; }
        public int? HttpStatusCode { get; init; }
        public ResourceResultKind Kind { get; init; }
        public bool DnsTested { get; init; }
        public bool DnsOk { get; init; }
        public long DnsMilliseconds { get; init; }
        public string DnsDetails { get; init; } = "";
        public string[] ResolvedAddresses { get; init; } = Array.Empty<string>();
        public string Details { get; init; } = "";

        /// <summary>TCP-контроль — отдельное соединение к хосту/порту.</summary>
        public bool TcpTested { get; init; }
        public bool TcpOk { get; init; }
        public long TcpMilliseconds { get; init; }
        public string TcpRemoteAddress { get; init; } = "";

        /// <summary>Явная TLS-проверка с SNI до HTTP-запроса.</summary>
        public bool TlsTested { get; init; }
        public bool TlsOk { get; init; }
        public long TlsMilliseconds { get; init; }
        public string TlsDetails { get; init; } = "";
        public bool HttpTested { get; init; }
        public string HttpDetails { get; init; } = "";

        public string DnsStageText => !DnsTested ? "не проверен" :
            DnsOk ? $"ОК · {DnsDetails} · {DnsMilliseconds} мс" : "ошибка · " + DnsDetails;

        public string TcpStageText => !TcpTested ? "не проверен" : TcpOk
            ? $"подключён · {TcpRemoteAddress} · {TcpMilliseconds} мс"
            : "не подключён · " + Details;

        public string TlsStageText => !TlsTested
            ? (Target.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "не нужен (HTTP)" : "не проверен")
            : TlsOk ? $"рукопожатие прошло · {TlsDetails} · {TlsMilliseconds} мс" : "не прошло · " + TlsDetails;

        public string HttpStageText => !HttpTested ? "не проверен" :
            HttpStatusCode is int status ? $"HTTP {status} · {HttpDetails}" : HttpDetails;

        public string StatusKey => !Ok ? "Danger" :
            HttpStatusCode is >= 400 ? "Warning" : "Success";

        public string StatusText
        {
            get
            {
                if (!Ok) return "Недоступен · " + Details;
                if (Target.IsGame) return $"Пинг · {Milliseconds} мс";
                if (HttpStatusCode is int status)
                {
                    if (status == 401) return $"Сеть доступна · сервер требует авторизацию (HTTP 401) · {Milliseconds} мс";
                    if (status == 403) return $"Сеть доступна · сервер отклонил запрос (HTTP 403) · {Milliseconds} мс";
                    if (status >= 400) return $"Сеть доступна · сервер вернул HTTP {status}; содержимое не подтверждено · {Milliseconds} мс";
                    if (status >= 300) return $"Сеть доступна · перенаправление HTTP {status} · {Milliseconds} мс";
                }
                return $"Доступен · {Milliseconds} мс";
            }
        }
    }

    public sealed class ResourceDiagnosisResult
    {
        public MonitorTarget Target { get; init; } = new();
        public ResourceProbeResult Direct { get; init; } = new();
        public ResourceProbeResult WithBypass { get; init; } = new();
        public ResourceDiagnosisKind Kind { get; init; }
        public string Level { get; init; } = "";
        public string Confidence { get; init; } = "";
        public string Summary { get; init; } = "";
        public DateTime CheckedAt { get; init; } = DateTime.Now;
        public string StrategyName { get; init; } = "";
        public bool BypassWasRunning { get; init; }
        public string BypassMode { get; init; } = "";
        public string NetworkAdapters { get; init; } = "";
        public string RouteTraceText { get; init; } = "";

        public string BuildReport()
        {
            var text = new StringBuilder();
            text.AppendLine("Zapret GUI — сетевой отчёт");
            text.AppendLine("Время: " + CheckedAt.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            text.AppendLine("Ресурс: " + Target.Name + " · " + Target.Url);
            text.AppendLine("Вывод: " + Level + " · уверенность " + Confidence);
            text.AppendLine(Summary);
            text.AppendLine("Стратегия: " + (string.IsNullOrWhiteSpace(StrategyName) ? "не определена" : StrategyName));
            text.AppendLine("Обход до проверки: " + (BypassWasRunning ? "включён" : "выключен") +
                (string.IsNullOrWhiteSpace(BypassMode) ? "" : " (" + BypassMode + ")"));
            text.AppendLine("Активные интерфейсы: " + (string.IsNullOrWhiteSpace(NetworkAdapters) ? "не определены" : NetworkAdapters));
            text.AppendLine("Без обхода: " + Direct.StatusText);
            AppendProbe(text, Direct);
            text.AppendLine("С текущей стратегией: " + WithBypass.StatusText);
            if (!ReferenceEquals(Direct, WithBypass)) AppendProbe(text, WithBypass);
            text.AppendLine("Примечание: тест сравнивает обычный маршрут и текущий обход; VPN автоматически не включается/выключается.");
            if (!string.IsNullOrWhiteSpace(RouteTraceText))
            {
                text.AppendLine("Трассировка IPv4 (ICMP; не проверяет HTTPS):");
                text.AppendLine(RouteTraceText);
            }
            return text.ToString().TrimEnd();
        }

        private static void AppendProbe(StringBuilder text, ResourceProbeResult probe)
        {
            text.AppendLine("  DNS: " + probe.DnsStageText);
            text.AppendLine("  TCP: " + probe.TcpStageText);
            text.AppendLine("  TLS: " + probe.TlsStageText);
            text.AppendLine("  HTTP: " + probe.HttpStageText);
        }

        public string StatusKey => Kind == ResourceDiagnosisKind.Available ? "Success" :
            Kind == ResourceDiagnosisKind.StrategyBreaks ? "Danger" : "Warning";
    }

    public sealed class DnsProbeResult
    {
        public bool Ok { get; init; }
        public long Milliseconds { get; init; }
        public int AddressCount { get; init; }
        public string[] Addresses { get; init; } = Array.Empty<string>();
        public string Details { get; init; } = "";
    }

    /// <summary>Проверяет DNS, TCP и HTTPS без системного прокси. WinDivert при этом продолжает работать.</summary>
    public static class ResourceProbe
    {
        public static async Task<DnsProbeResult> CheckDnsAsync(MonitorTarget target,
            CancellationToken ct = default)
        {
            var host = string.IsNullOrWhiteSpace(target.Host) ? new Uri(target.Url).Host : target.Host;
            return await CheckDnsAsync(host, ct).ConfigureAwait(false);
        }

        public static async Task<DnsProbeResult> CheckDnsAsync(string host,
            CancellationToken ct = default)
        {
            var started = DateTime.UtcNow;
            try
            {
                // v2.2.4: 3 секунды было слишком мало — на медленном или «задумавшемся» DNS
                // (особенно при включённом обходе и зашифрованном DNS) ресурс помечался
                // недоступным, хотя браузер открывал сайт по кэшу. Даём 5 секунд и один повтор.
                System.Net.IPAddress[] addresses = Array.Empty<System.Net.IPAddress>();
                var timedOut = false;
                for (var attempt = 0; attempt < 2 && addresses.Length == 0; attempt++)
                {
                    var wait = attempt == 0 ? 5000 : 3000;
                    using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lookupCts.CancelAfter(wait);
                    try
                    {
                        addresses = await Dns.GetHostAddressesAsync(host, lookupCts.Token).ConfigureAwait(false);
                        timedOut = false;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        timedOut = true;
                    }
                }

                if (addresses.Length == 0 && timedOut)
                {
                    return new DnsProbeResult
                    {
                        Milliseconds = Elapsed(started),
                        Details = "DNS не ответил за 5 с (два запроса)"
                    };
                }

                return new DnsProbeResult
                {
                    Ok = addresses.Length > 0,
                    Milliseconds = Elapsed(started),
                    AddressCount = addresses.Length,
                    Addresses = addresses.Select(address => address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    Details = addresses.Length > 0
                        ? $"получено адресов: {addresses.Length} ({string.Join(", ", addresses.Take(4).Select(address => address.ToString()))}{(addresses.Length > 4 ? ", …" : "")})"
                        : "DNS не вернул адреса"
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new DnsProbeResult { Milliseconds = Elapsed(started), Details = "тайм-аут DNS" };
            }
            catch (SocketException ex)
            {
                return new DnsProbeResult { Milliseconds = Elapsed(started), Details = "DNS: " + Short(ex.Message) };
            }
            catch (Exception ex)
            {
                return new DnsProbeResult { Milliseconds = Elapsed(started), Details = "DNS: " + Short(ex.Message) };
            }
        }

        public static async Task<ResourceProbeResult> CheckAsync(MonitorTarget target,
            CancellationToken ct = default)
        {
            var started = DateTime.UtcNow;
            DnsProbeResult? dns = null;
            var tcpTested = false;
            var tcpOk = false;
            var tcpMilliseconds = 0L;
            var tcpAddress = "";
            var tlsTested = false;
            var tlsOk = false;
            var tlsMilliseconds = 0L;
            var tlsDetails = "";
            var httpTested = false;
            var uri = new Uri(target.Url);
            try
            {
                var host = string.IsNullOrWhiteSpace(target.Host) ? uri.Host : target.Host;
                dns = await CheckDnsAsync(host, ct).ConfigureAwait(false);
                if (!dns.Ok)
                    return Failure(target, started, ResourceResultKind.DnsError, dns.Details, dns);

                var port = target.Port > 0 ? target.Port : uri.Port;
                var tcpStarted = DateTime.UtcNow;
                using var tcp = new TcpClient();
                tcpTested = true;
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Failure(target, started, ResourceResultKind.Timeout, "TCP: тайм-аут подключения", dns,
                        tcpTested: true);
                }
                tcpOk = true;
                tcpMilliseconds = Elapsed(tcpStarted);
                tcpAddress = (tcp.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address.ToString() ?? "адрес не определён";

                if (target.IsGame)
                {
                    return new ResourceProbeResult
                    {
                        Target = target,
                        Ok = true,
                        TcpTested = true,
                        TcpOk = true,
                        TcpMilliseconds = tcpMilliseconds,
                        TcpRemoteAddress = tcpAddress,
                        Milliseconds = tcpMilliseconds,
                        Kind = ResourceResultKind.Available,
                        DnsTested = true,
                        DnsOk = dns.Ok,
                        DnsMilliseconds = dns.Milliseconds,
                        DnsDetails = dns.Details,
                        ResolvedAddresses = dns.Addresses,
                        Details = $"TCP подключён к {tcpAddress} за {tcpMilliseconds} мс · DNS {dns.Details}"
                    };
                }

                if (uri.Scheme == Uri.UriSchemeHttps)
                {
                    tlsTested = true;
                    var tlsStarted = DateTime.UtcNow;
                    try
                    {
                        using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        tlsCts.CancelAfter(TimeSpan.FromSeconds(8));
                        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = host,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                        }, tlsCts.Token).ConfigureAwait(false);
                        tlsOk = true;
                        tlsDetails = ssl.SslProtocol.ToString();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        tlsDetails = "тайм-аут TLS-рукопожатия";
                        return Failure(target, started, ResourceResultKind.Timeout, tlsDetails, dns,
                            tcpTested: true, tcpOk: true, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                            tlsTested: true, tlsOk: false, tlsMilliseconds: Elapsed(tlsStarted), tlsDetails: tlsDetails);
                    }
                    catch (Exception ex)
                    {
                        tlsDetails = Short(ex.Message);
                        return Failure(target, started, ResourceResultKind.TlsError,
                            "TCP подключён, TLS-рукопожатие не прошло: " + tlsDetails, dns,
                            tcpTested: true, tcpOk: true, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                            tlsTested: true, tlsOk: false, tlsMilliseconds: Elapsed(tlsStarted), tlsDetails: tlsDetails);
                    }
                    tlsMilliseconds = Elapsed(tlsStarted);
                }

                (bool Ok, int Status, string Error, ResourceResultKind Kind) attempt = default;
                for (var tryIndex = 0; tryIndex < 2; tryIndex++)
                {
                    httpTested = true;
                    attempt = await TryHttpsAsync(target.Url, ct).ConfigureAwait(false);
                    if (attempt.Ok || ct.IsCancellationRequested) break;
                    if (tryIndex == 0) await Task.Delay(400, ct).ConfigureAwait(false);
                }

                if (attempt.Ok)
                {
                    return new ResourceProbeResult
                    {
                        Target = target,
                        Ok = true,
                        TcpTested = true,
                        TcpOk = true,
                        TcpMilliseconds = tcpMilliseconds,
                        TcpRemoteAddress = tcpAddress,
                        TlsTested = tlsTested,
                        TlsOk = tlsOk,
                        TlsMilliseconds = tlsMilliseconds,
                        TlsDetails = tlsDetails,
                        HttpTested = true,
                        HttpDetails = "сервер ответил",
                        Milliseconds = Elapsed(started),
                        HttpStatusCode = attempt.Status,
                        Kind = ResourceResultKind.Available,
                        DnsTested = true,
                        DnsOk = dns.Ok,
                        DnsMilliseconds = dns.Milliseconds,
                        DnsDetails = dns.Details,
                        ResolvedAddresses = dns.Addresses,
                        Details = $"HTTP {attempt.Status} · TCP {tcpAddress} · DNS {dns.Details}"
                    };
                }

                var httpDetails = string.IsNullOrWhiteSpace(attempt.Error)
                    ? (attempt.Status > 0 ? "HTTP " + attempt.Status : "сервер не ответил")
                    : attempt.Error;
                var reason = attempt.Kind == ResourceResultKind.TlsError
                    ? "HTTPS-запрос: ошибка TLS"
                    : attempt.Kind == ResourceResultKind.Timeout
                        ? "HTTPS-запрос: тайм-аут"
                        : $"HTTPS-запрос: ошибка HTTP ({attempt.Status})";
                return Failure(target, started, attempt.Kind, reason + ": " + httpDetails, dns,
                    tcpTested: true, tcpOk: true, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                    tlsTested: tlsTested, tlsOk: tlsOk, tlsMilliseconds: tlsMilliseconds, tlsDetails: tlsDetails,
                    httpTested: true, httpDetails: httpDetails);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Failure(target, started, ResourceResultKind.Timeout, "тайм-аут", dns,
                    tcpTested: tcpTested, tcpOk: tcpOk, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                    tlsTested: tlsTested, tlsOk: tlsOk, tlsMilliseconds: tlsMilliseconds, tlsDetails: tlsDetails,
                    httpTested: httpTested);
            }
            catch (SocketException ex)
            {
                return Failure(target, started, ResourceResultKind.TcpError, "TCP: " + Short(ex.Message), dns,
                    tcpTested: true, tcpOk: false, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                    tlsTested: tlsTested, tlsOk: tlsOk, tlsMilliseconds: tlsMilliseconds, tlsDetails: tlsDetails,
                    httpTested: httpTested);
            }
            catch (Exception ex)
            {
                return Failure(target, started, ResourceResultKind.Unknown, Short(ex.Message), dns,
                    tcpTested: tcpTested, tcpOk: tcpOk, tcpMilliseconds: tcpMilliseconds, tcpAddress: tcpAddress,
                    tlsTested: tlsTested, tlsOk: tlsOk, tlsMilliseconds: tlsMilliseconds, tlsDetails: tlsDetails,
                    httpTested: httpTested);
            }
        }

        /// <summary>Один HTTPS-запрос без системного прокси. Любой код &lt; 500 считается успехом:
        /// TLS-рукопожатие и TCP прошли, сервер ответил (204/302/404 на служебные пути).</summary>
        private static async Task<(bool Ok, int Status, string Error, ResourceResultKind Kind)> TryHttpsAsync(
            string url, CancellationToken ct)
        {
            try
            {
                using var handler = new System.Net.Http.HttpClientHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false
                };
                using var http = new System.Net.Http.HttpClient(handler)
                {
                    Timeout = TimeSpan.FromSeconds(8)
                };
                using var response = await http.GetAsync(url,
                    System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                var ok = status > 0 && status < 500;
                return (ok, status, ok ? "" : "HTTP " + status, ResourceResultKind.HttpError);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (false, 0, "тайм-аут HTTPS", ResourceResultKind.Timeout);
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                var text = ex.Message;
                var kind = text.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                           text.Contains("TLS", StringComparison.OrdinalIgnoreCase)
                    ? ResourceResultKind.TlsError
                    : ResourceResultKind.HttpError;
                return (false, 0, Short(text), kind);
            }
            catch (Exception ex)
            {
                return (false, 0, Short(ex.Message), ResourceResultKind.Unknown);
            }
        }

        private static ResourceProbeResult Failure(MonitorTarget target, DateTime started,
            ResourceResultKind kind, string details, DnsProbeResult? dns = null,
            bool tcpTested = false, bool tcpOk = false, long tcpMilliseconds = 0, string tcpAddress = "",
            bool tlsTested = false, bool tlsOk = false, long tlsMilliseconds = 0, string tlsDetails = "",
            bool httpTested = false, string httpDetails = "")
            => new()
            {
                Target = target,
                Ok = false,
                TcpTested = tcpTested,
                TcpOk = tcpOk,
                TcpMilliseconds = tcpMilliseconds,
                TcpRemoteAddress = tcpAddress,
                TlsTested = tlsTested,
                TlsOk = tlsOk,
                TlsMilliseconds = tlsMilliseconds,
                TlsDetails = tlsDetails,
                HttpTested = httpTested,
                HttpDetails = httpDetails,
                Milliseconds = Elapsed(started),
                Kind = kind,
                DnsTested = dns != null,
                DnsOk = dns?.Ok ?? false,
                DnsMilliseconds = dns?.Milliseconds ?? 0,
                DnsDetails = dns?.Details ?? "DNS не проверен",
                ResolvedAddresses = dns?.Addresses ?? Array.Empty<string>(),
                Details = details
            };

        private static long Elapsed(DateTime started)
            => (long)(DateTime.UtcNow - started).TotalMilliseconds;

        private static string Short(string text)
            => text.Length > 180 ? text.Substring(0, 180) : text;
    }

    public static class MonitorTargetStore
    {
        /// <summary>
        /// Минимальный набор ресурсов «из коробки»: только то, что нужно проверять каждый день.
        /// Всё остальное (ChatGPT, PUBG, Phasmophobia и т. п.) пользователь добавляет сам — иначе список
        /// раздувается и в нём появляются заведомо недоступные хосты.
        /// </summary>
        private static readonly (string Name, string Url)[] DefaultTargets =
        {
            ("YouTube", "https://www.youtube.com/generate_204"),
            ("Discord", "https://discord.com/api/v9/gateway"),
            ("Steam", "https://store.steampowered.com/"),
            ("GitHub", "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt"),
        };

        /// <summary>Хосты, которые прошлые версии добавляли автоматически. Убираем их при старте.</summary>
        private static readonly string[] RetiredBuiltInHosts =
        {
            "chatgpt.com", "openai.com", "www.pubg.com", "pubg.com", "front.pubg.com",
            "prozone.pubg.com", "api.kineticgames.co.uk"
        };

        /// <summary>Базовые ресурсы «из коробки». Единственный источник встроенного списка:
        /// им пользуются и «Обзор» (быстрая проверка), и фоновая проверка ресурсов.</summary>
        public static IReadOnlyList<MonitorTarget> BuiltInTargets { get; } =
            DefaultTargets.Select(t => MonitorTarget.CreateBuiltIn(t.Name, t.Url)).ToList();

        public static void EnsureDefaults(AppSettings settings)
        {
            settings.MonitorTargets ??= new List<MonitorTarget>();

            // 1. Убираем автоматически добавленные ранее «лишние» ресурсы и отключённые пользователем.
            settings.MonitorTargets.RemoveAll(t =>
                t.IsBuiltIn && RetiredBuiltInHosts.Any(h => t.Host.Equals(h, StringComparison.OrdinalIgnoreCase)));

            // 2. Убираем дубли по хосту (в старых настройках бывало два PUBG с разными URL).
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            settings.MonitorTargets.RemoveAll(t => !seen.Add(t.Host.Trim()));

            // 3. Возвращаем базовую тройку, если пользователь её удалил.
            foreach (var (name, url) in DefaultTargets)
            {
                var host = new Uri(url).Host;
                if (settings.MonitorTargets.Any(x => x.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
                    continue;
                settings.MonitorTargets.Insert(0, MonitorTarget.CreateBuiltIn(name, url));
            }
        }

        public static (bool Ok, string Message) AddToGeneralList(AppSettings settings, MonitorTarget target)
        {
            try
            {
                var path = System.IO.Path.Combine(settings.EnginePath, "lists", "list-general-user.txt");
                StrategyParser.EnsureUserLists(settings.EnginePath);
                var lines = System.IO.File.ReadAllLines(path).ToList();
                if (lines.Any(line => line.Trim().Equals(target.Host, StringComparison.OrdinalIgnoreCase)))
                    return (true, $"{target.Host} уже есть в list-general-user.txt");
                using var writer = System.IO.File.AppendText(path);
                writer.WriteLine(target.Host);
                return (true, $"{target.Host} добавлен в list-general-user.txt. Перезапустите обход для применения.");
            }
            catch (Exception ex)
            {
                return (false, "Не удалось добавить ресурс в список: " + ex.Message);
            }
        }

        /// <summary>v1.32.5: быстрый пресет для ChatGPT — добавляет все домены OpenAI в обход и мониторинг.</summary>
        public static (bool Ok, string Message) AddChatGptPreset(AppSettings settings)
        {
            var domains = new[]
            {
                "chatgpt.com", "chat.openai.com", "openai.com", "api.openai.com", "auth.openai.com", "auth0.openai.com", "cdn.openai.com", "oaistatic.com", "cdn.oaistatic.com", "oaiusercontent.com"
            };
            var added = 0;
            var skipped = 0;
            try
            {
                var path = System.IO.Path.Combine(settings.EnginePath, "lists", "list-general-user.txt");
                StrategyParser.EnsureUserLists(settings.EnginePath);
                var lines = System.IO.File.ReadAllLines(path).Select(l => l.Trim().ToLowerInvariant()).ToHashSet();
                using var writer = System.IO.File.AppendText(path);
                foreach (var d in domains)
                {
                    if (lines.Contains(d.ToLowerInvariant())) { skipped++; continue; }
                    writer.WriteLine(d);
                    added++;
                }
                // также добавляем в мониторинг если нет
                foreach (var d in new[] { "chatgpt.com", "openai.com" })
                {
                    var url = "https://" + d;
                    var host = d;
                    if (!settings.MonitorTargets.Any(x => x.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
                    {
                        var name = d == "chatgpt.com" ? "ChatGPT" : "OpenAI";
                        settings.MonitorTargets.Add(MonitorTarget.CreateBuiltIn(name, url));
                    }
                }
                SettingsStore.Save(settings);
                var msg = added > 0 ? $"ChatGPT пресет: добавлено {added} доменов в обход, пропущено {skipped}. Перезапустите обход." : $"Все домены ChatGPT уже в списке (пропущено {skipped}). Мониторинг обновлён.";
                return (true, msg);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось применить ChatGPT пресет: " + ex.Message);
            }
        }

        /// <summary>v1.32.6: пресет для PUBG — фикс ошибки 2610.1.1.</summary>
        public static (bool Ok, string Message) AddPubgPreset(AppSettings settings)
        {
            var domains = new[]
            {
                "pubg.com", "krafton.com", "playbattlegrounds.com", "prozone.pubg.com", "prod-live-front.playbattlegrounds.com", "pubg.ru"
            };
            var added = 0;
            var skipped = 0;
            try
            {
                var path = System.IO.Path.Combine(settings.EnginePath, "lists", "list-general-user.txt");
                StrategyParser.EnsureUserLists(settings.EnginePath);
                var lines = System.IO.File.ReadAllLines(path).Select(l => l.Trim().ToLowerInvariant()).ToHashSet();
                using var writer = System.IO.File.AppendText(path);
                foreach (var d in domains)
                {
                    if (lines.Contains(d.ToLowerInvariant())) { skipped++; continue; }
                    writer.WriteLine(d);
                    added++;
                }
                if (!settings.MonitorTargets.Any(x => x.Host.Equals("www.pubg.com", StringComparison.OrdinalIgnoreCase)))
                    settings.MonitorTargets.Add(MonitorTarget.CreateBuiltIn("PUBG", "https://www.pubg.com"));
                settings.GameFilterProfileId = "pubg";
                settings.GameModeActive = false;
                EngineService.SetGameFilterMode(settings.EnginePath, GameFilterMode.TcpAndUdp);
                SettingsStore.Save(settings);
                var msg = added > 0 ? $"PUBG пресет: добавлено {added} доменов, профиль PUBG включён (UDP 7086-7995,10000-10100,17300-17999). Перезапустите обход." : $"PUBG домены уже в списке (пропущено {skipped}), профиль PUBG включён.";
                return (true, msg);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось применить PUBG пресет: " + ex.Message);
            }
        }

        /// <summary>v1.34.0: пресет для Phasmophobia — фикс лобби (Steam P2P + Photon).</summary>
        public static (bool Ok, string Message) AddPhasmophobiaPreset(AppSettings settings)
        {
            var domains = new[]
            {
                "kineticgames.co.uk", "api.kineticgames.co.uk", "phasmophobia.com", "photonengine.io", "ns.photonengine.io", "ns-eu.photonengine.io", "exitgames.com", "exitgamescloud.com", "app.exitgamescloud.com", "app-eu.exitgamescloud.com", "euw1.exitgamescloud.com", "eu.exitgamescloud.com", "ns.exitgames.com", "photonengine.com", "steamcommunity.com", "steampowered.com", "unity3d.com", "unity.com"
            };
            var added = 0;
            var skipped = 0;
            try
            {
                var path = System.IO.Path.Combine(settings.EnginePath, "lists", "list-general-user.txt");
                StrategyParser.EnsureUserLists(settings.EnginePath);
                var lines = System.IO.File.ReadAllLines(path).Select(l => l.Trim().ToLowerInvariant()).ToHashSet();
                using var writer = System.IO.File.AppendText(path);
                foreach (var d in domains)
                {
                    if (lines.Contains(d.ToLowerInvariant())) { skipped++; continue; }
                    writer.WriteLine(d);
                    added++;
                }
                // Phasmophobia лобби — Steam P2P, поэтому профиль исключает Steam-порты, не мешает DISCORD voice
                // EU fix: Photon-хосты в exclude (wss ломается от fake), чтобы лобби не таймаутило
                try
                {
                    var excludePath = System.IO.Path.Combine(settings.EnginePath, "lists", "list-exclude-user.txt");
                    StrategyParser.EnsureUserLists(settings.EnginePath);
                    var exLines = System.IO.File.Exists(excludePath) ? System.IO.File.ReadAllLines(excludePath).Select(l => l.Trim().ToLowerInvariant()).ToHashSet() : new HashSet<string>();
                    var photonHosts = new[] { "photonengine.io", "ns.photonengine.io", "ns-eu.photonengine.io", "exitgamescloud.com", "app.exitgamescloud.com", "app-eu.exitgamescloud.com", "euw1.exitgamescloud.com", "eu.exitgamescloud.com" };
                    using var exWriter = System.IO.File.AppendText(excludePath);
                    foreach (var h in photonHosts)
                        if (!exLines.Contains(h.ToLowerInvariant())) exWriter.WriteLine(h);
                    exWriter.Flush();
                }
                catch { }
                settings.GameFilterProfileId = "phasmophobia";
                settings.GameModeActive = false;
                EngineService.SetGameFilterMode(settings.EnginePath, GameFilterMode.TcpAndUdp);
                // добавляем мониторинг для проверки лобби (не спамит — по умолчанию выкл, но можно вкл)
                if (!settings.MonitorTargets.Any(x => x.Host.Equals("api.kineticgames.co.uk", StringComparison.OrdinalIgnoreCase)))
                {
                    var t = MonitorTarget.CreateBuiltIn("Phasmophobia", "https://api.kineticgames.co.uk");
                    t.Enabled = false;
                    settings.MonitorTargets.Add(t);
                }
                SettingsStore.Save(settings);
                var msg = added > 0 ? $"Phasmophobia пресет: добавлено {added} доменов, профиль Phasmophobia включён (исключены Steam P2P 27000-27200). Перезапустите обход." : $"Phasmophobia домены уже в списке (пропущено {skipped}), профиль Phasmophobia включён.";
                return (true, msg);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось применить Phasmophobia пресет: " + ex.Message);
            }
        }
    }
}
