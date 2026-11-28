using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using ClaudeSetup;

namespace ClaudomeInstaller;

public static class PayloadLoader
{
    public const string ZipResourceName = "ClaudomeSetup.Payload.zip";
    public const string MetaResourceName = "ClaudomeSetup.payload-metadata.json";

    public static EmbeddedPayloadMetadata LoadMetadata()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(MetaResourceName)
            ?? throw new SetupException("安装程序缺少内嵌版本元数据，请重新下载官方 Claudome-Setup.exe。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonSerializer.Deserialize<EmbeddedPayloadMetadata>(reader.ReadToEnd(), JsonFile.Format)
            ?? throw new SetupException("安装程序元数据无法解析。");
    }

    public static Stream OpenPayloadZipStream()
    {
        var asm = Assembly.GetExecutingAssembly();
        return asm.GetManifestResourceStream(ZipResourceName)
            ?? throw new SetupException("安装程序缺少内嵌程序载荷，请重新下载官方 Claudome-Setup.exe。");
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--inspect-payload")
        {
            try
            {
                var meta = PayloadLoader.LoadMetadata();
                using var zipStream = PayloadLoader.OpenPayloadZipStream();
                var liveZipSha = Convert.ToHexString(SHA256.HashData(zipStream)).ToLowerInvariant();
                var info = new
                {
                    meta.Version,
                    meta.Channel,
                    meta.ProductName,
                    meta.ZipName,
                    meta.ZipSha256,
                    liveZipSha256 = liveZipSha,
                    zipMatch = string.Equals(liveZipSha, meta.ZipSha256, StringComparison.OrdinalIgnoreCase),
                    meta.ExeSha256,
                    meta.ReleaseFiles
                };
                var json = JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true });
                if (args.Length > 1) File.WriteAllText(args[1], json, new UTF8Encoding(false));
                else Console.WriteLine(json);
                return info.zipMatch ? 0 : 2;
            }
            catch (Exception ex)
            {
                if (args.Length > 1) File.WriteAllText(args[1], ex.ToString(), new UTF8Encoding(false));
                else Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        if (args.Length > 0 && args[0] == "--silent-install")
        {
            // Non-interactive mode used for reproducible automated acceptance verification (I01-I12).
            string? targetDir = null;
            string? recordPath = null;
            string? uninstallKey = null;
            string? startMenuDir = null;
            string? desktopDir = null;
            string? resultOut = null;
            var createDesktop = false;
            var isRepair = false;
            var noRegistry = false;

            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--dir" when i + 1 < args.Length: targetDir = args[++i]; break;
                    case "--record" when i + 1 < args.Length: recordPath = args[++i]; break;
                    case "--uninstall-key" when i + 1 < args.Length: uninstallKey = args[++i]; break;
                    case "--start-menu" when i + 1 < args.Length: startMenuDir = args[++i]; break;
                    case "--desktop" when i + 1 < args.Length: desktopDir = args[++i]; createDesktop = true; break;
                    case "--result" when i + 1 < args.Length: resultOut = args[++i]; break;
                    case "--repair": isRepair = true; break;
                    case "--no-registry": noRegistry = true; break;
                }
            }

            try
            {
                var meta = PayloadLoader.LoadMetadata();
                using var zipStream = PayloadLoader.OpenPayloadZipStream();
                var opts = new InstallOperationOptions(
                    TargetDirectory: targetDir ?? InstallationManager.DefaultInstallDirectory,
                    CreateStartMenuShortcut: !string.IsNullOrWhiteSpace(startMenuDir),
                    CreateDesktopShortcut: createDesktop,
                    IsRepair: isRepair,
                    WriteWindowsRegistry: !noRegistry,
                    RecordPathOverride: recordPath,
                    UninstallSubKeyOverride: uninstallKey,
                    StartMenuDirectoryOverride: startMenuDir,
                    DesktopDirectoryOverride: desktopDir);
                var result = InstallationManager.ExecuteInstallOrUpgradeAsync(zipStream, meta, opts).GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(resultOut))
                    JsonFile.Write(resultOut, result);
                return 0;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(resultOut))
                    JsonFile.Write(resultOut, new { Succeeded = false, Error = ex.Message });
                return 1;
            }
        }

        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show(Redaction.SafeError(e.Exception), "Claudome 安装程序", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        };
        var window = new SetupWizardWindow();
        return app.Run(window);
    }
}
