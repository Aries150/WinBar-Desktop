using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WinBar
{
    internal static class SystemProcess
    {
        public static async Task<string> RunAsync(string fileName, string arguments, TimeSpan timeout, Encoding? encoding = null)
        {
            using var deadline = new CancellationTokenSource(timeout);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, fileName), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {fileName}.");
            Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token))
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"{fileName} exited with {process.ExitCode}: {(await error.ConfigureAwait(false)).Trim()}");
                return await output.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) { Config.Log($"{fileName} cleanup: {ex.Message}"); }
                throw new TimeoutException($"{fileName} did not finish in {timeout.TotalSeconds:g} seconds.");
            }
        }
    }
}
