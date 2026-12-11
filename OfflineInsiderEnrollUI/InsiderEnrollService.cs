using System;
using System.ComponentModel;
using System.IO;
using System.Diagnostics;
using Microsoft.Windows.ApplicationModel.Resources;
using System.Text;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace OfflineInsiderEnrollUI;

internal enum InsiderChannel { Future = 1, Experimental = 2, Beta = 3, ReleasePreview = 4 }
internal enum FlightSigningStatus { RequiresAdministrator, Unavailable, Enabled, Disabled }
internal sealed record InsiderStatus(int Build, int Revision, string Version, bool IsServer, bool IsManaged,
    bool IsEnrolled, string? Branch, InsiderChannel? Channel, FlightSigningStatus FlightSigning)
{
    internal bool IsSupported => Build >= 17763;
    internal bool IsFuturePlatform => Build >= 29000;
    internal bool Is26H1 => Build is >= 28000 and < 29000;
}

internal static class InsiderEnrollService
{
    private const string SelfHost = @"SOFTWARE\Microsoft\WindowsSelfHost";

    internal static Task<InsiderStatus> ReadAsync() => Task.Run(Read);

    private static InsiderStatus Read()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var os = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        using var self = machine.OpenSubKey(SelfHost + @"\Applicability");
        using var updatePolicy = machine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
        using var previewPolicy = machine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\PreviewBuilds");
        using var diagnosticsPolicy = machine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection");
        bool managed = updatePolicy?.GetValue("ManagePreviewBuilds") is not null ||
            updatePolicy?.GetValue("TargetReleaseVersion") is 1 ||
            previewPolicy?.GetValue("AllowBuildPreview") is 0 ||
            diagnosticsPolicy?.GetValue("AllowTelemetry") is int diagnosticLevel && diagnosticLevel < 3;
        _ = int.TryParse(os?.GetValue("CurrentBuildNumber")?.ToString(), out int build);
        if (build == 0) build = Environment.OSVersion.Version.Build;
        var branch = self?.GetValue("BranchName") as string;
        var upgradeTarget = self?.GetValue("FlightUpgradeTarget") as int?;
        var channel = ResolveChannel(branch, upgradeTarget, build);
        bool enrolled = !string.IsNullOrWhiteSpace(branch) && self?.GetValue("IsBuildFlightingEnabled") is not 0;
        return new InsiderStatus(build, os?.GetValue("UBR") as int? ?? 0,
            os?.GetValue("DisplayVersion") as string ?? "",
            (os?.GetValue("InstallationType") as string)?.Contains("Server", StringComparison.OrdinalIgnoreCase) == true,
            managed, enrolled, branch, channel, ReadFlightSigning());
    }

    internal static InsiderChannel? ResolveChannel(string? branch, int? upgradeTarget, int build) =>
        branch?.ToUpperInvariant() switch
        {
            "DEV" or "EXPERIMENTAL" => upgradeTarget == -1 || build >= 29000
                ? InsiderChannel.Future : InsiderChannel.Experimental,
            "BETA" => InsiderChannel.Beta,
            "RELEASEPREVIEW" => InsiderChannel.ReleasePreview,
            _ => null // Preserve legacy or unknown names as read-only status.
        };

    internal static bool CanSelect(InsiderChannel channel, InsiderStatus system) =>
        system.IsSupported && !system.IsManaged && (channel switch
        {
            InsiderChannel.Future => system.Build >= 22000,
            InsiderChannel.Experimental or InsiderChannel.Beta =>
                system.Build >= 22000 && !system.IsFuturePlatform && !system.IsServer,
            InsiderChannel.ReleasePreview => !system.IsFuturePlatform,
            _ => false
        });

    private static FlightSigningStatus ReadFlightSigning()
    {
        try
        {
            // Microsoft requires an elevated token even for a read-only query.
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return FlightSigningStatus.RequiresAdministrator;

            var current = ReadBcd("/enum {current}");
            if (current is not null) return ParseFlightSigning(current, currentOnly: false);

            // Older or localized builds can reject the explicit alias here. The fallback
            // must still find {current}, never substitute another installed boot entry.
            var active = ReadBcd("/enum ACTIVE");
            return active is null ? FlightSigningStatus.Unavailable : ParseFlightSigning(active, currentOnly: true);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return FlightSigningStatus.Unavailable;
        }
    }

    private static string? ReadBcd(string arguments)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "bcdedit.exe"),
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage),
            CreateNoWindow = true
        });
        if (process is null) return null;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output : null;
    }

    internal static FlightSigningStatus ParseFlightSigning(string output, bool currentOnly)
    {
        bool foundCurrent = !currentOnly;
        foreach (var line in output.Split('\n'))
        {
            string trimmed = line.Trim();
            if (currentOnly && foundCurrent && trimmed.Length == 0) break;
            var fields = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            if (currentOnly && !foundCurrent && fields.Length == 2 &&
                fields[1].Equals("{current}", StringComparison.OrdinalIgnoreCase))
            {
                foundCurrent = true;
                continue;
            }
            if (!foundCurrent || !fields[0].Equals("flightsigning", StringComparison.OrdinalIgnoreCase)) continue;
            return fields[1].ToUpperInvariant() switch
            {
                "YES" or "ON" or "是" or "启用" => FlightSigningStatus.Enabled,
                "NO" or "OFF" or "否" or "禁用" => FlightSigningStatus.Disabled,
                _ => FlightSigningStatus.Unavailable
            };
        }
        // Successfully enumerated current entry, without the optional flight signing flag.
        return foundCurrent ? FlightSigningStatus.Disabled : FlightSigningStatus.Unavailable;
    }


    internal static async Task ApplyAsync(InsiderChannel? channel)
    {
        var before = await ReadAsync().ConfigureAwait(false);
        if (!before.IsSupported || before.IsManaged || channel is { } choice && !CanSelect(choice, before))
            throw new InvalidOperationException("This configuration is not available on this device.");

        string action = channel switch
        {
            InsiderChannel.Future => "1", InsiderChannel.Experimental => "2", InsiderChannel.Beta => "3",
            InsiderChannel.ReleasePreview => "4", null => "8", _ => throw new ArgumentOutOfRangeException(nameof(channel))
        };
        // The payload is a packaged resource, so the template does not need a
        // custom project item. Stage only after UAC, inside the protected Windows directory.
        var resources = new ResourceLoader();
        _ = resources.GetString("OfflineEngineLicense"); // Keep the upstream notice with the embedded engine.
        string payload = Convert.ToBase64String(Convert.FromBase64String(resources.GetString("OfflineEnginePayload")));
        string command = "$ErrorActionPreference='Stop';" +
            "$file=[IO.Path]::Combine($env:SystemRoot,'OfflineInsider-'+[Guid]::NewGuid().ToString('N')+'.cmd');" +
            "$owned=$false;try{$bytes=[Convert]::FromBase64String('" + payload + "');" +
            "$raw=[IO.MemoryStream]::new($bytes);$zip=[IO.Compression.GZipStream]::new($raw,[IO.Compression.CompressionMode]::Decompress);" +
            "$stream=[IO.File]::Open($file,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);$owned=$true;" +
            "try{$zip.CopyTo($stream)}finally{$stream.Dispose();$zip.Dispose();$raw.Dispose()};" +
            "& ([IO.Path]::Combine($env:SystemRoot,'System32','cmd.exe')) /d /v:off /c $file --gui " + action + ";$result=$LASTEXITCODE;" +
            "}finally{if($owned -and [IO.File]::Exists($file)){[IO.File]::Delete($file)}};exit $result";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            WorkingDirectory = Environment.SystemDirectory,
            Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(command)),
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Enrollment engine did not start.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"OfflineInsiderEnroll: {process.ExitCode}");
        var after = await ReadAsync().ConfigureAwait(false);
        if (channel is null ? after.IsEnrolled : !after.IsEnrolled || after.Channel != channel)
            throw new InvalidOperationException("Windows did not report the requested enrollment state.");
    }

    internal static void Restart()
    {
        using var result = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
            Arguments = "/r /t 0",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException();
    }
}
