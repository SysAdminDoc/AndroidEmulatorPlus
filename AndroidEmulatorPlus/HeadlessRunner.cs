using AndroidEmulatorPlus.Services;
using Microsoft.Extensions.DependencyInjection;

namespace AndroidEmulatorPlus;

public sealed class HeadlessRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton<LogService>();
        sc.AddSingleton<SettingsService>();
        sc.AddSingleton<SdkLocator>();
        sc.AddSingleton<AdbService>();
        sc.AddSingleton<EmulatorService>();
        sc.AddSingleton<AvdService>();
        sc.AddSingleton<SdkmanagerService>();
        sc.AddSingleton<RootService>();
        sc.AddSingleton<MagiskService>();
        sc.AddSingleton<DownloadService>();
        sc.AddSingleton<HashVerificationService>();
        sc.AddSingleton<CacheDiagnosticsService>();
        sc.AddSingleton<MigrationService>();
        sc.AddSingleton<AppService>();
        sc.AddSingleton<ConfigService>();
        sc.AddSingleton<QemuImgService>();
        sc.AddSingleton<DeviceMonitor>();
        sc.AddSingleton<ApkSignerService>();
        sc.AddSingleton<BundleInstallerService>();
        sc.AddSingleton<NetworkProfileService>();
        sc.AddSingleton<PresetService>();
        sc.AddSingleton<SnapshotService>();
        sc.AddSingleton<ConsoleService>();
        sc.AddSingleton<UpdateService>();
        sc.AddSingleton<ReleasePreflightService>();
        sc.AddSingleton<RecipeService>();

        await using var sp = sc.BuildServiceProvider();
        var log = sp.GetRequiredService<LogService>();
        var sdk = sp.GetRequiredService<SdkLocator>();

        log.EntryAdded += entry => Console.WriteLine(entry.Display);

        var opts = ParseArgs(args);
        if (opts.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (opts.Migrate && (opts.Phone is null || opts.Emulator is null || opts.Package is null || opts.Leg is null))
        {
            Console.Error.WriteLine("--migrate needs --phone, --emulator, --package and --leg.");
            return 2;
        }
        if (opts.Migrate && (!AdbService.IsSafeAndroidPackageName(opts.Package!) || !MigrationRunner.LegOrder.Contains(opts.Leg!)))
        {
            Console.Error.WriteLine("--package has to be an app's package name, and --leg one of: " + string.Join(", ", MigrationRunner.LegOrder));
            return 2;
        }

        if (opts is { TargetAvd: null, CreateAvd: null } && (opts.Root || opts.InstallApks.Count > 0))
        {
            Console.Error.WriteLine("--root and --install-apps need --avd or --create-avd.");
            return 2;
        }

        sdk.Refresh();
        if (!sdk.IsReady)
        {
            Console.Error.WriteLine("SDK not found or incomplete. Run the GUI to install cmdline-tools first.");
            return 1;
        }

        var avdSvc = sp.GetRequiredService<AvdService>();
        var adb = sp.GetRequiredService<AdbService>();

        if (opts.Migrate)
            return await RunMigrateLegAsync(sp.GetRequiredService<MigrationService>(), adb, log, opts.Phone!, opts.Emulator!, opts.Package!, opts.Leg!, opts.ForceNoBackup);

        if (opts.Launch is not null)
            return await RunLaunchAsync(sp.GetRequiredService<EmulatorService>(), opts.Launch, EmulatorService.FailedLaunchWindow);

        if (opts.CreateAvd is not null)
        {
            log.Info($"Creating AVD '{opts.CreateAvd}'...");
            var image = opts.Image ?? "system-images;android-35;google_apis_playstore;x86_64";
            var device = opts.Device ?? "pixel_7";
            var r = await avdSvc.CreateAsync(opts.CreateAvd, image, device);
            if (!r.Success)
            {
                Console.Error.WriteLine("AVD creation failed: " + r.Combined.Trim());
                return 1;
            }
            log.Success($"AVD '{opts.CreateAvd}' created.");
        }

        var targetAvd = opts.CreateAvd ?? opts.TargetAvd;

        if (targetAvd is not null && (opts.Root || opts.InstallApks.Count > 0))
        {
            var exit = await RunAvdAsync(sp.GetRequiredService<RootService>(), adb, log, targetAvd, opts.Root, opts.InstallApks);
            if (exit != 0) return exit;
        }

        log.Success("Headless run complete.");
        return 0;
    }

    /// <summary>Copies one part of an app. 0 when it's copied or there was nothing to copy, otherwise 1.</summary>
    public static async Task<int> RunMigrateLegAsync(
        MigrationService migration, AdbService adb, LogService log, string phone, string emulator, string package, string leg, bool forceNoBackup)
    {
        MigrationLegReceipt done;
        try
        {
            var avd = await adb.AvdNameForSerialAsync(emulator);
            // When the last migration is the one this part belongs to, its receipt has to say the part is done now.
            var last = migration.ReadLatestReceipt();
            var prior = last is not null && last.SourceSerial == phone && last.TargetSerial == emulator
                && (last.TargetAvd is null || last.TargetAvd == avd)
                && last.Packages.Any(p => p.Package == package && p.Legs.Any(l => l.Leg == leg)) ? last : null;
            var plan = new MigrationPlan(phone, emulator, [new MigrationItem(package, [leg])])
            {
                TargetAvd = avd,
                CopyNoBackupData = forceNoBackup,
                Prior = prior,
            };
            var receipt = await new MigrationRunner(migration, log).RunAsync(plan, null, r =>
            {
                if (prior is null) return;
                try { migration.WriteReceipt(r); }
                catch (Exception ex) { log.Warning("Failed to write migration receipt: " + ex.Message); }
            }, CancellationToken.None);
            done = receipt.Packages.Single(p => p.Package == package).Legs.Single(l => l.Leg == leg);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{leg} failed for {package}: {ex.Message}");
            return 1;
        }
        if (done.Status == "success") return 0;
        Console.Error.WriteLine($"{leg} not copied for {package}: {done.Detail}");
        if (leg == "internal" && !forceNoBackup)
            Console.Error.WriteLine("On the command line, --force-no-backup copies an app's data even if the app doesn't allow backups.");
        return 1;
    }

    /// <summary>Starts an AVD the way the app does. 1 when it didn't start or stopped again right away.</summary>
    public static async Task<int> RunLaunchAsync(EmulatorService emulator, string avd, TimeSpan watch)
    {
        try { emulator.Launch(avd); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"'{avd}' didn't start: {ex.Message}");
            return 1;
        }
        var deadline = DateTime.UtcNow + watch;
        while (emulator.RunningAvdNames.Contains(avd, StringComparer.OrdinalIgnoreCase))
        {
            if (DateTime.UtcNow > deadline) return 0;
            await Task.Delay(200);
        }
        await Task.Delay(200); // The reason is written to the log right after it left the list.
        return 1;
    }

    /// <summary>
    /// Starts the AVD if it isn't running, roots it if asked, then installs the APKs. 1 when it didn't start or `su` didn't
    /// answer as root.
    /// </summary>
    public static async Task<int> RunAvdAsync(RootService root, AdbService adb, LogService log, string avd, bool rootIt, IReadOnlyList<string> apks)
    {
        try
        {
            var status = new Progress<string>(s => log.Info(s));
            var rooted = rootIt && await root.RootAsync(avd, newerMagisk: null, status, l => log.Detail(l), download: null, CancellationToken.None);
            var emu = await root.BootAsync(avd, status, CancellationToken.None);
            foreach (var apk in apks)
            {
                if (!System.IO.File.Exists(apk))
                {
                    log.Warning($"APK not found: {apk}");
                    continue;
                }
                log.Info($"Installing {apk}...");
                var r = await adb.InstallAsync(emu.Serial, new[] { apk });
                if (r.Success || r.Combined.Contains("Success"))
                    log.Success($"Installed {System.IO.Path.GetFileName(apk)}");
                else
                    log.Warning($"Install failed: {r.Combined.Trim()}");
            }
            if (!rootIt || rooted) return 0;
            Console.Error.WriteLine($"'{avd}' started with Magisk, but su doesn't answer as root yet. {RootService.NextStep(RootService.TestedMagisk)}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            AndroidEmulatorPlus --headless [options]

            Options:
              --create-avd <name>    Create a new AVD with the given name
              --image <path>         System image package (default: android-35 Google Play x86_64)
              --device <profile>     Device profile (default: pixel_7)
              --avd <name>           Target an existing AVD (for --root / --install-apps)
              --launch <name>        Start an AVD and return. This is what desktop shortcuts use
              --root                 Root the AVD with Magisk after creating/launching
              --install-apps <apks>  Install one or more APK files (space-separated, must be last)
              --migrate              Copy one app leg from a phone to an emulator. Needs:
                --phone <serial>       Source phone
                --emulator <serial>    Target emulator
                --package <name>       App package
                --leg <name>           apk, internal, external or obb
                --force-no-backup      Copy internal data even if the app doesn't allow backups
              --help                 Show this help
            """);
    }

    private sealed class HeadlessOptions
    {
        public bool ShowHelp;
        public string? CreateAvd;
        public string? Image;
        public string? Device;
        public string? TargetAvd;
        public string? Launch;
        public bool Root;
        public bool Migrate;
        public string? Phone;
        public string? Emulator;
        public string? Package;
        public string? Leg;
        public bool ForceNoBackup;
        public List<string> InstallApks = [];
    }

    private static HeadlessOptions ParseArgs(string[] args)
    {
        var opts = new HeadlessOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--help" or "-h":
                    opts.ShowHelp = true;
                    break;
                case "--headless":
                    break;
                case "--create-avd":
                    if (i + 1 < args.Length) opts.CreateAvd = args[++i];
                    break;
                case "--image":
                    if (i + 1 < args.Length) opts.Image = args[++i];
                    break;
                case "--device":
                    if (i + 1 < args.Length) opts.Device = args[++i];
                    break;
                case "--avd":
                    if (i + 1 < args.Length) opts.TargetAvd = args[++i];
                    break;
                case "--launch":
                    if (i + 1 < args.Length) opts.Launch = args[++i];
                    break;
                case "--root":
                    opts.Root = true;
                    break;
                case "--migrate":
                    opts.Migrate = true;
                    break;
                case "--phone":
                    if (i + 1 < args.Length) opts.Phone = args[++i];
                    break;
                case "--emulator":
                    if (i + 1 < args.Length) opts.Emulator = args[++i];
                    break;
                case "--package":
                    if (i + 1 < args.Length) opts.Package = args[++i];
                    break;
                case "--leg":
                    if (i + 1 < args.Length) opts.Leg = args[++i].ToLowerInvariant();
                    break;
                case "--force-no-backup":
                    opts.ForceNoBackup = true;
                    break;
                case "--install-apps":
                    while (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                        opts.InstallApks.Add(args[++i]);
                    break;
            }
        }
        return opts;
    }
}
