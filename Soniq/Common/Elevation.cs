using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace Soniq.Common;

public sealed record ElevatedResult(bool Success, bool Cancelled, string Output);

/// <summary>Runs a PowerShell script with administrator rights (one UAC prompt) and reports its outcome.</summary>
public static class Elevation
{
    public static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static async Task<ElevatedResult> RunPowerShellAsync(string script, TimeSpan? timeout = null)
    {
        var log = Path.Combine(Path.GetTempPath(), $"soniq-admin-{Guid.NewGuid():N}.log");
        var wrapped = $$"""
            $ErrorActionPreference = 'Stop'
            $log = '{{log.Replace("'", "''")}}'
            try {
            {{script}}
              'OK' | Out-File -FilePath $log -Append -Encoding utf8
              exit 0
            } catch {
              ('ERROR: ' + $_.Exception.Message) | Out-File -FilePath $log -Append -Encoding utf8
              exit 1
            }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        var info = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = IsAdministrator ? "" : "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(info);
            if (process == null) return new ElevatedResult(false, false, "Could not start PowerShell.");
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return new ElevatedResult(false, false, "The admin task timed out.");
            }
            var output = File.Exists(log) ? (await File.ReadAllTextAsync(log)).Trim() : "";
            return new ElevatedResult(process.ExitCode == 0, false, output);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ElevatedResult(false, true, "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            return new ElevatedResult(false, false, ex.Message);
        }
        finally
        {
            try { if (File.Exists(log)) File.Delete(log); } catch { }
        }
    }

    public static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}
