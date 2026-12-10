using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RotinaClone.Infrastructure.Native
{
    public static class PowerShellRunner
    {
        public static async Task<(int ExitCode, string Output, string Error)> RunCommandAsync(
            string command,
            string args = "",
            int timeoutMs = 10000,
            Action<string>? outputLineCallback = null,
            CancellationToken cancellationToken = default)
        {
            var tcs = new TaskCompletionSource<(int ExitCode, string Output, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);

            var psi = new ProcessStartInfo
            {
                FileName = command,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();

            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (outputBuilder) outputBuilder.AppendLine(e.Data);
                    try { outputLineCallback?.Invoke(e.Data); } catch { }
                }
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (errorBuilder) errorBuilder.AppendLine(e.Data);
                    try { outputLineCallback?.Invoke($"[STDERR] {e.Data}"); } catch { }
                }
            };

            process.Exited += (s, e) =>
            {
                try
                {
                    // Ensure async readers finish flushing remaining lines
                    process.WaitForExit();
                }
                catch { }

                string outText;
                string errText;
                lock (outputBuilder) outText = outputBuilder.ToString();
                lock (errorBuilder) errText = errorBuilder.ToString();

                int exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }

                tcs.TrySetResult((exitCode, outText, errText));
            };

            CancellationTokenRegistration cancelReg = default;
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (cancellationToken.CanBeCanceled)
                {
                    cancelReg = cancellationToken.Register(() =>
                    {
                        KillProcessSafe(process);
                        tcs.TrySetCanceled(cancellationToken);
                    });
                }

                using var timeoutCts = new CancellationTokenSource(timeoutMs);
                var delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
                var completedTask = await Task.WhenAny(tcs.Task, delayTask);

                if (completedTask != tcs.Task)
                {
                    KillProcessSafe(process);
                    return (-1, string.Empty, "Command timed out");
                }

                return await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                KillProcessSafe(process);
                throw;
            }
            catch (Exception ex)
            {
                return (-1, string.Empty, ex.Message);
            }
            finally
            {
                cancelReg.Dispose();
                try { process.Dispose(); } catch { }
            }
        }

        private static void KillProcessSafe(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                try
                {
                    if (!process.HasExited) process.Kill();
                }
                catch { }
            }
        }

        public static async Task<(int ExitCode, string Output, string Error)> RunPowerShellScriptAsync(
            string scriptContent,
            int timeoutMs = 10000,
            Action<string>? outputLineCallback = null,
            CancellationToken cancellationToken = default)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(scriptContent);
            string base64Script = Convert.ToBase64String(bytes);
            return await RunCommandAsync("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {base64Script}", timeoutMs, outputLineCallback, cancellationToken);
        }
    }
}
