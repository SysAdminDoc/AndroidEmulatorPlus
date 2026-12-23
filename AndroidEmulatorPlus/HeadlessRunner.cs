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

        sdk.Refresh();
        if (!sdk.IsReady)
        {
            Console.Error.WriteLine("SDK not found or incomplete. Run the GUI to install cmdline-tools first.");
            return 1;
        }

        var avdSvc = sp.GetRequiredService<AvdService>();
        var emuSvc = sp.GetRequiredService<EmulatorService>();
        var adb = sp.GetRequiredService<AdbService>();

        if (opts.Migrate)
            return await RunMigrateLegAsync(sp.GetRequiredService<MigrationService>(), log, opts);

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
            log.Info($"Launching AVD '{targetAvd}'...");
            emuSvc.Launch(targetAvd, coldBoot: true);

            log.Info("Waiting for emulator boot...");
            var emu = await FindTargetEmulatorAsync(adb, targetAvd);
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (emu is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(3000);
                emu = await FindTargetEmulatorAsync(adb, targetAvd);
            }
            if (emu is null)
            {
                Console.Error.WriteLine("Emulator did not appear within 3 minutes.");
                return 1;
            }
            var booted = await adb.WaitForBootAsync(emu.Serial, TimeSpan.FromMinutes(3));
            if (!booted)
            {
                Console.Error.WriteLine("Emulator did not finish booting.");
                return 1;
            }
            log.Success($"Emulator booted: {emu.Serial}");

            if (opts.Root)
            {
                log.Info("Rooting...");
                var rootSvc = sp.GetRequiredService<RootService>();
                var ramdisk = rootSvc.FindRamdiskFor(targetAvd);
                if (ramdisk is null)
                {
                    Console.Error.WriteLine("Ramdisk not found for this AVD.");
                    return 1;
                }
                var rel = rootSvc.RelativeRamdiskPath(ramdisk);
                if (rel is null)
                {
                    Console.Error.WriteLine("Cannot resolve relative ramdisk path.");
                    return 1;
                }
                var orig = ramdisk + ".original";
                if (!System.IO.File.Exists(orig)) System.IO.File.Copy(ramdisk, orig);
                var progress = new Progress<string>(s => log.Info(s));
                var ok = await rootSvc.PatchAsync(rel, progress, l => log.Detail(l), CancellationToken.None);
                if (!ok)
                {
                    Console.Error.WriteLine("Root patching failed.");
                    return 1;
                }
                log.Success("Ramdisk patched.");
            }

            if (opts.InstallApks.Count > 0)
            {
                foreach (var apk in opts.InstallApks)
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
            }
        }

        log.Success("Headless run complete.");
        return 0;
    }

    private static async Task<int> RunMigrateLegAsync(MigrationService migration, LogService log, HeadlessOptions opts)
    {
        if (opts.Phone is null || opts.Emulator is null || opts.Package is null || opts.Leg is null)
        {
            Console.Error.WriteLine("--migrate needs --phone, --emulator, --package and --leg.");
            return 2;
        }
        var r = await migration.TransferLegAsync(opts.Phone, opts.Emulator, opts.Package, opts.Leg, CancellationToken.None);
        if (!r.Success)
        {
            Console.Error.WriteLine($"{opts.Leg} failed for {opts.Package}: {r.Detail}");
            return 1;
        }
        log.Success($"{opts.Leg} ok for {opts.Package} ({r.Detail}).");
        return 0;
    }

    private static async Task<Models.Device?> FindTargetEmulatorAsync(AdbService adb, string avdName)
    {
        var emulators = (await adb.ListDevicesAsync())
            .Where(static d => d.IsEmulator && d.IsOnline)
            .ToList();
        if (emulators.Count == 1) return emulators[0];
        if (emulators.Count == 0) return null;

        foreach (var emulator in emulators)
        {
            if (string.Equals(await adb.AvdNameForSerialAsync(emulator.Serial), avdName, StringComparison.OrdinalIgnoreCase))
                return emulator;
        }
        return null;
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
              --root                 Root the AVD with Magisk after creating/launching
              --install-apps <apks>  Install one or more APK files (space-separated, must be last)
              --migrate              Copy one app leg from a phone to an emulator. Needs:
                --phone <serial>       Source phone
                --emulator <serial>    Target emulator
                --package <name>       App package
                --leg <name>           apk, internal, external or obb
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
        public bool Root;
        public bool Migrate;
        public string? Phone;
        public string? Emulator;
        public string? Package;
        public string? Leg;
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
                    if (i + 1 < args.Length) opts.Leg = args[++i];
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
