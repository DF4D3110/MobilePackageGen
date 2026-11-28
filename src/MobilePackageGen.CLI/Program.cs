namespace MobilePackageGen
{
    internal class Program
    {
        private static void Main(string[] args)
        {
            Console.WriteLine(@"
Mobile Package Generator Tool
OneCore Image Designer Preview
");

            // Elevate to TrustedInstaller when not already running as TI.
            if (!TrustedInstallerHelper.IsTrustedInstaller())
            {
                try
                {
                    Console.WriteLine("Relaunching under TrustedInstaller...");
                    TrustedInstallerHelper.ElevateSelf(typeof(Program).Assembly.Location, args);
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Warning] Failed to elevate to TrustedInstaller: {ex.Message}");
                    Console.WriteLine("Continuing with current privileges; some operations may fail.");
                }
            }

            if (args.Length < 2)
            {
                PrintHelp();
                return;
            }

            // Optional switches (removed from the input list before resolving inputs/output):
            //   --uncompressed-manifests : decompress DCM manifests to plain XML in output cabinets
            //   --full / -f              : also export complete image content (all feature manifests,
            //                              update history, partition inventories, package inventory)
            //   --dump-partitions        : with --full, also write raw .img dumps of every partition
            //   --dump-file <p>:<path>   : copy one image-relative file out (repeatable)
            List<string> argList = [.. args];

            bool fullExport = false;
            bool dumpPartitions = false;
            bool metadataOnly = false;
            List<string> dumpFiles = [];

            if (argList.Remove("--uncompressed-manifests") || argList.Remove("/u"))
            {
                CBSBuilder.UseUncompressedManifests = true;
                Console.WriteLine("Manifests will be decompressed to plain XML (DCM compression disabled).");
            }

            if (argList.Remove("--full") || argList.Remove("-f"))
            {
                fullExport = true;
                Console.WriteLine("Full image content export enabled.");
            }

            if (argList.Remove("--dump-partitions"))
            {
                dumpPartitions = true;
                fullExport = true;
                Console.WriteLine("Raw partition dumps enabled (implies --full).");
            }

            if (argList.Remove("--progress") || argList.Remove("-p"))
            {
                Logging.LogPerFileProgress = true;
                Logging.LogProgressBarsToFile = true;
                Console.WriteLine("Per-file progress output enabled (logs will be much larger).");
            }

            if (argList.Remove("--metadata-only"))
            {
                metadataOnly = true;
                fullExport = true;
                Console.WriteLine("Metadata only: image content is exported, package cabinets are not rebuilt (implies --full).");
            }

            for (int i = 0; i < argList.Count; i++)
            {
                if (argList[i] == "--dump-file" || argList[i] == "/d")
                {
                    if (i + 1 >= argList.Count)
                    {
                        Console.WriteLine("[Error] --dump-file requires a <partition>:<image path> value.");
                        return;
                    }

                    dumpFiles.Add(argList[i + 1]);
                    argList.RemoveRange(i, 2);
                    i--;
                }
            }

            string[] inputArgs = argList[..^1].ToArray();
            string outputFolder = argList[^1];

            // Route a copy of all logs into the build output directory.
            Logging.SetLogFile(Path.Combine(outputFolder, "build.log"));

            IEnumerable<IDisk> disks = DiskLoader.LoadDisks(inputArgs);

            if (!disks.Any())
            {
                PrintHelp();
                return;
            }

            BuildMetadataHandler.GetOEMInput(disks, outputFolder);
            BuildMetadataHandler.GetFeatureManifests(disks, outputFolder);

            List<AppxPackage> appList = BuildMetadataHandler.GetAppList(disks);

            AppBuilder.BuildApps(disks, outputFolder, appList);

            UpdateHistory.UpdateHistory? updateHistory = BuildMetadataHandler.GetUpdateHistory(disks);

            FullImageExporter.ExportResult? exportResult = null;

            if (fullExport)
            {
                exportResult = FullImageExporter.Export(disks, outputFolder, updateHistory, new FullImageExporter.ExportOptions
                {
                    DumpPartitions = dumpPartitions,
                    IncludeFileLists = true,
                    IncludePackageInventory = true
                });
            }

            foreach (string dumpFile in dumpFiles)
            {
                FullImageExporter.DumpFile(disks, dumpFile, outputFolder);
            }

            if (!metadataOnly)
            {
                CBSBuilder.BuildCBS(disks, outputFolder, updateHistory);

                SPKGBuilder.BuildSPKG(disks, outputFolder, updateHistory);

                DriverBuilder.BuildDrivers(disks, outputFolder, updateHistory);
            }

            if (exportResult is not null)
            {
                FullImageExporter.WriteReport(exportResult);
            }

            Console.WriteLine("The operation completed successfully.");
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Remember to run the tool as Trusted Installer (TI).");
            Console.WriteLine();
            Console.WriteLine("You need to pass at least 2 parameters:");
            Console.WriteLine(@"	<Path to MainOS/Data/EFIESP> <Output folder CBSs>");
            Console.WriteLine("Examples:");
            Console.WriteLine(@"	 D: C:\OutputCabs");
            Console.WriteLine(@"	 D: E: F: C:\OutputCabs");
            Console.WriteLine();
            Console.WriteLine("Optional switch:  --uncompressed-manifests  (decompress DCM manifests to plain XML in output cabinets)");
            Console.WriteLine("Optional switch:  --full / -f               (export complete image content: every feature manifest,");
            Console.WriteLine("                                              update history, per-partition file lists, package inventory)");
            Console.WriteLine("Optional switch:  --dump-partitions         (with --full: also write raw .img dumps of every partition)");
            Console.WriteLine("Optional switch:  --dump-file <part>:<path> (copy one image-relative file out; repeatable,");
            Console.WriteLine("                                              e.g. MainOS:PROGRAMS\\UpdateOS\\UpdateOS.wim)");
            Console.WriteLine("Optional switch:  --metadata-only          (with --full: export metadata / manifests / inventories only,");
            Console.WriteLine("                                              do not rebuild any package cabinet)");
            Console.WriteLine("Optional switch:  --progress / -p           (per-file progress lines; interactive use only, logs get large)");
            Console.WriteLine();
            Console.WriteLine("You need to pass 2 parameters:");
            Console.WriteLine(@"	<Path to FFU File> <Output folder CBSs>");
            Console.WriteLine("Example:");
            Console.WriteLine(@"	 D:\Flash.ffu C:\OutputCabs");
            Console.WriteLine();
            Console.WriteLine("You need to pass at least 2 parameters:");
            Console.WriteLine(@"	<Path to VHDx> <Output folder CBSs>");
            Console.WriteLine("Examples:");
            Console.WriteLine(@"	 D:\LUN0.vhdx C:\OutputCabs");
            Console.WriteLine(@"	 D:\LUN0.vhdx D:\LUN1.vhdx D:\LUN2.vhdx C:\OutputCabs");
            Console.WriteLine();
            Console.WriteLine("You need to pass 2 parameters:");
            Console.WriteLine(@"	<Path to WIM File> <Output folder CBSs>");
            Console.WriteLine("Example:");
            Console.WriteLine(@"	 D:\Flash.wim C:\OutputCabs");
        }
    }
}