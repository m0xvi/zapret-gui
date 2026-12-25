using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGui.Core
{
    /// <summary>Вспомогательные проверки маршрута и активных сетевых интерфейсов.</summary>
    public static class NetworkDiagnosticTools
    {
        public static string GetActiveAdapterSummary()
        {
            try
            {
                var adapters = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                    .Select(adapter =>
                    {
                        var possibleTunnel = adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                            adapter.Name.Contains("vpn", StringComparison.OrdinalIgnoreCase) ||
                            adapter.Name.Contains("tun", StringComparison.OrdinalIgnoreCase) ||
                            adapter.Name.Contains("wireguard", StringComparison.OrdinalIgnoreCase);
                        return adapter.Name + " (" + adapter.NetworkInterfaceType +
                            (possibleTunnel ? ", возможный VPN/туннель" : "") + ")";
                    })
                    .ToArray();
                return adapters.Length == 0 ? "Активные сетевые адаптеры не найдены" : string.Join("; ", adapters);
            }
            catch (Exception ex)
            {
                return "Не удалось получить сетевые адаптеры: " + ex.Message;
            }
        }

        /// <summary>
        /// Выполняет IPv4 tracert без reverse DNS. ICMP-маршрут не подтверждает доступность TCP/TLS/HTTPS.
        /// </summary>
        public static async Task<string> TraceRouteAsync(string host, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(host))
                return "Для трассировки не задан хост.";

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var startInfo = new ProcessStartInfo
            {
                FileName = "tracert.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.GetEncoding(866),
                StandardErrorEncoding = Encoding.GetEncoding(866)
            };
            startInfo.ArgumentList.Add("-d");
            startInfo.ArgumentList.Add("-4");
            startInfo.ArgumentList.Add("-h");
            startInfo.ArgumentList.Add("10");
            startInfo.ArgumentList.Add("-w");
            startInfo.ArgumentList.Add("700");
            startInfo.ArgumentList.Add(host);

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start()) return "Не удалось запустить tracert.exe.";
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    try { process.Kill(true); } catch { }
                    await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                    return "Трассировка остановлена по тайм-ауту (30 с).";
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
                    throw;
                }

                var output = await stdoutTask.ConfigureAwait(false);
                var error = await stderrTask.ConfigureAwait(false);
                var text = (output + Environment.NewLine + error).Trim();
                return text.Length == 0 ? "tracert.exe не вернул вывод (код " + process.ExitCode + ")." : text;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return "Не удалось выполнить трассировку: " + ex.Message;
            }
        }
    }
}
