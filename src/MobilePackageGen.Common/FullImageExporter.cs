using DiscUtils;
using MobilePackageGen.GZip;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;

namespace MobilePackageGen
{
    /// <summary>
    /// Exports a complete, self contained dump of an image set:
    ///   - OEMInput.xml and UpdateHistory.xml (raw copies)
    ///   - every FeatureManifest found on the image (not just the ones OEMInput references)
    ///   - per partition file inventories and, optionally, raw partition images
    ///   - an inventory of every package the image declares (CBS / SPKG / Driver / Appx)
    ///   - a human readable report (<c>ExportReport.md</c>) that summarises the whole export
    /// The package cabinets themselves are still produced by the regular builders; this class only makes
    /// sure nothing else from the source image is lost, so the image can be inspected or rebuilt later.
    /// </summary>
    public static class FullImageExporter
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        private const string OemInputPath = @"Windows\ImageUpdate\OEMInput.xml";
        private const string ImageUpdateDir = @"Windows\ImageUpdate";
        private const string DuSharedDir = @"SharedData\DuShared";

        private static readonly string[] FmVendors = ["Microsoft", "OEM"];

        public sealed class ExportOptions
        {
            /// <summary>Write a raw copy of every partition (<c>Partitions\&lt;name&gt;.img</c>). Very large.</summary>
            public bool DumpPartitions { get; set; }

            /// <summary>Write <c>Partitions\&lt;name&gt;\files.tsv</c> with every file of every partition.</summary>
            public bool IncludeFileLists { get; set; } = true;

            /// <summary>Write <c>Inventory\packages.tsv</c> with every declared package.</summary>
            public bool IncludePackageInventory { get; set; } = true;
        }

        public sealed class PartitionStat
        {
            public string Disk = "";
            public string Name = "";
            public Guid Id;
            public Guid Type;
            public long Size;
            public string FileSystem = "";
            public int FileCount;
            public long TotalFileBytes;
            public int WofFileCount;
            public int Errors;
            public bool Dumped;
            public readonly List<string> Roles = [];
        }

        public sealed class PackageStat
        {
            public string Type = "";
            public string Partition = "";
            public string Name = "";
            public string Architecture = "";
            public string Version = "";
            public string Language = "";
            public string SourcePath = "";
            public string TargetPath = "";
            public string Notes = "";
        }

        public sealed class ExportResult
        {
            public string OutputFolder = "";
            public string? OemInputSource;
            public string? UpdateHistorySource;
            public readonly List<string> UpdateHistoryCandidates = [];
            public int FeatureManifestCount;
            public int FeatureManifestReferenced;
            public int FeatureManifestUnreferenced;
            public int ReferencedFeatureManifestResolved;
            public int ReferencedFeatureManifestReconstructed;
            public readonly List<string> MissingFeatureManifests = [];
            public readonly List<string> MicrosoftFeatures = [];
            public readonly List<string> OemFeatures = [];
            public int OemInputFeatureCount;
            public int OemInputFeaturesResolved;
            public readonly List<PartitionStat> Partitions = [];
            public readonly List<PackageStat> Packages = [];
            public readonly List<string> Warnings = [];
            public readonly List<string> UnattributedOemPackages = [];
        }

        public static ExportResult Export(IEnumerable<IDisk> disks, string outputFolder, UpdateHistory.UpdateHistory? updateHistory, ExportOptions options)
        {
            Directory.CreateDirectory(outputFolder);

            ExportResult result = new()
            {
                OutputFolder = outputFolder
            };

            Logging.Log("Exporting complete image content (metadata, feature manifests, partition inventories)...");

            ExportOemInput(disks, outputFolder, result);
            ExportUpdateHistory(disks, outputFolder, result);
            ExportFeatureManifests(disks, outputFolder, result);
            ExportPartitions(disks, outputFolder, options, result);

            if (options.IncludePackageInventory)
            {
                ExportPackageInventory(disks, outputFolder, updateHistory, result);
            }

            ExportLooseContent(disks, outputFolder, result);

            ExportReferencedFeatureManifests(disks, outputFolder, result);

            WriteFeatureMap(disks, outputFolder, result);

            WriteUnattributedOemPackages(outputFolder, result);

            return result;
        }

        /// <summary>
        /// Copies a single image-relative file out of the image. <paramref name="spec"/> is
        /// <c>&lt;partition name&gt;:&lt;image relative path&gt;</c> (e.g. <c>MainOS:PROGRAMS\UpdateOS\UpdateOS.wim</c>),
        /// or just the path when it is unique across all partitions.
        /// </summary>
        public static bool DumpFile(IEnumerable<IDisk> disks, string spec, string outputFolder)
        {
            spec = spec.Trim();

            int separator = spec.IndexOf(':');

            string? partitionFilter = null;
            string imagePath;

            if (separator > 1 && !spec[..separator].Contains('\\') && !spec[..separator].Contains('/'))
            {
                partitionFilter = spec[..separator];
                imagePath = spec[(separator + 1)..];
            }
            else
            {
                imagePath = spec;
            }

            imagePath = imagePath.Replace('/', '\\').TrimStart('\\');

            List<(IPartition Partition, IFileSystem FileSystem)> matches = [];

            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                if (partitionFilter is not null && !string.Equals(partition.Name, partitionFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (SafeFileExists(fileSystem, imagePath))
                {
                    matches.Add((partition, fileSystem));
                }
            }

            if (matches.Count == 0)
            {
                Logging.Log($"Dump file not found: {spec}", LoggingLevel.Warning);
                return false;
            }

            bool dumpedOnce = false;

            foreach ((IPartition partition, IFileSystem fileSystem) in matches)
            {
                string destination = Path.Combine(outputFolder, "Files", CleanName(partition.Name), imagePath.Replace('\\', Path.DirectorySeparatorChar));

                if (dumpedOnce)
                {
                    destination = Path.Combine(outputFolder, "Files", CleanName(partition.Name) + "_dup", imagePath.Replace('\\', Path.DirectorySeparatorChar));
                }

                CopyFileOut(fileSystem, imagePath, destination);
                Logging.Log($"Dumped {partition.Name}:{imagePath} -> {destination}");
                dumpedOnce = true;
            }

            return true;
        }

        /// <summary>Writes <c>Inventory\packages.tsv</c> and <c>ExportReport.md</c>; call once the builders are done.</summary>
        public static void WriteReport(ExportResult result)
        {
            string outputFolder = result.OutputFolder;

            if (string.IsNullOrEmpty(outputFolder) || !Directory.Exists(outputFolder))
            {
                return;
            }

            StringBuilder tsv = new("Type\tPartition\tName\tArchitecture\tVersion\tLanguage\tSourcePath\tTargetPath\tStatus\tNotes\n");

            foreach (PackageStat package in result.Packages)
            {
                string resolvedTarget = Path.IsPathRooted(package.TargetPath)
                    ? package.TargetPath
                    : Path.Combine(outputFolder, package.TargetPath);

                string status;

                if (string.IsNullOrEmpty(package.TargetPath))
                {
                    status = "unresolved";
                }
                else if (File.Exists(resolvedTarget))
                {
                    status = "present";
                }
                else
                {
                    status = "absent";
                }

                tsv.Append(package.Type).Append('\t')
                   .Append(package.Partition).Append('\t')
                   .Append(package.Name).Append('\t')
                   .Append(package.Architecture).Append('\t')
                   .Append(package.Version).Append('\t')
                   .Append(package.Language).Append('\t')
                   .Append(package.SourcePath).Append('\t')
                   .Append(package.TargetPath).Append('\t')
                   .Append(status).Append('\t')
                   .Append(package.Notes).Append('\n');
            }

            string inventoryDir = Path.Combine(outputFolder, "Inventory");
            Directory.CreateDirectory(inventoryDir);
            File.WriteAllText(Path.Combine(inventoryDir, "packages.tsv"), tsv.ToString(), Utf8NoBom);

            StringBuilder report = new();

            report.AppendLine("# MobilePackageGen export report");
            report.AppendLine();
            report.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            report.AppendLine($"Output folder: `{outputFolder}`");
            report.AppendLine();

            report.AppendLine("## Partitions");
            report.AppendLine();
            report.AppendLine("| Disk | Partition | ID | Type | Size | File system | Files | Bytes | Roles |");
            report.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");

            foreach (PartitionStat partition in result.Partitions)
            {
                report.AppendLine($"| {partition.Disk} | {partition.Name} | {partition.Id} | {partition.Type} | {partition.Size} | {partition.FileSystem} | {partition.FileCount} | {partition.TotalFileBytes} | {string.Join(", ", partition.Roles)} |");
            }

            report.AppendLine();
            report.AppendLine("## Metadata");
            report.AppendLine();
            report.AppendLine($"- OEMInput.xml: {(result.OemInputSource == null ? "**not found**" : $"`{result.OemInputSource}`")}");
            report.AppendLine($"- UpdateHistory.xml: {(result.UpdateHistorySource == null ? "**not found**" : $"`{result.UpdateHistorySource}`")}");

            if (result.UpdateHistoryCandidates.Count > 0)
            {
                report.AppendLine("- UpdateHistory.xml candidates:");

                foreach (string candidate in result.UpdateHistoryCandidates)
                {
                    report.AppendLine($"  - `{candidate}`");
                }
            }

            report.AppendLine();
            report.AppendLine("## Feature manifests");
            report.AppendLine();
            report.AppendLine($"- Found on the image: {result.FeatureManifestCount}");
            report.AppendLine($"- Referenced by OEMInput (found on the image): {result.FeatureManifestReferenced}");
            report.AppendLine($"- Not referenced by OEMInput: {result.FeatureManifestUnreferenced}");
            report.AppendLine("- Copied to `FeatureManifests\\{Microsoft,OEM}\\`; see `FeatureManifests\\index.tsv` for size / sha256 / referenced flag.");
            report.AppendLine($"- OEMInput `<AdditionalFMs>` entries: {result.ReferencedFeatureManifestResolved} found in the image, "
                            + $"{result.ReferencedFeatureManifestReconstructed} reconstructed from the packages installed in the image, "
                            + $"{result.MissingFeatureManifests.Count - result.ReferencedFeatureManifestReconstructed} without a reconstruction.");
            report.AppendLine("- Every `<AdditionalFM>` is mirrored to the canonical path it was referenced by (`ReferencedFMs\\...`), see `ReferencedFMs\\referenced.tsv`.");

            if (result.MissingFeatureManifests.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("- Not shipped as a file in the image (build time inputs). For each one see `ReferencedFMs\\<canonical path>`"
                                + " and the `.NOT_FOUND.txt` next to it:");

                foreach (string missing in result.MissingFeatureManifests)
                {
                    report.AppendLine($"  - `{missing}`");
                }
            }

            report.AppendLine();
            report.AppendLine("## OEMInput feature coverage");
            report.AppendLine();
            report.AppendLine($"- OEMInput declares {result.OemInputFeatureCount} feature(s): {result.MicrosoftFeatures.Count} Microsoft, {result.OemFeatures.Count} OEM.");
            report.AppendLine($"- Resolved to at least one package or feature group: {result.OemInputFeaturesResolved}");
            report.AppendLine("- See `FeatureManifests\\feature_map.tsv` for the per feature manifest / package attribution.");

            if (result.UnattributedOemPackages.Count > 0)
            {
                report.AppendLine();
                report.AppendLine($"- {result.UnattributedOemPackages.Count} non-Microsoft package(s) of the image are not declared by any feature manifest present in the image"
                                + " (most likely a BSP add-on kit manifest that is not part of this image); see `FeatureManifests\\unattributed_packages.tsv`:");

                foreach (string name in result.UnattributedOemPackages)
                {
                    report.AppendLine($"  - `{name}`");
                }
            }
            report.AppendLine();

            report.AppendLine("## Packages");
            report.AppendLine();

            foreach (IGrouping<string, PackageStat> group in result.Packages.GroupBy(x => x.Type))
            {
                report.AppendLine($"- {group.Key}: {group.Count()}");
            }

            int present = result.Packages.Count(x =>
            {
                string resolved = Path.IsPathRooted(x.TargetPath) ? x.TargetPath : Path.Combine(outputFolder, x.TargetPath);
                return !string.IsNullOrEmpty(x.TargetPath) && File.Exists(resolved);
            });

            report.AppendLine($"- Output files present: {present} / {result.Packages.Count} (see `Inventory\\packages.tsv` for per package status)");
            report.AppendLine();

            if (result.Warnings.Count > 0)
            {
                report.AppendLine("## Warnings");
                report.AppendLine();

                foreach (string warning in result.Warnings)
                {
                    report.AppendLine($"- {warning}");
                }

                report.AppendLine();
            }

            report.AppendLine("## Output layout");
            report.AppendLine();
            report.AppendLine("```");
            report.AppendLine("OEMInput.xml                       OEMInput as stored in the image");
            report.AppendLine("UpdateHistory.xml                  UpdateHistory as stored in the image");
            report.AppendLine("FeatureManifests/{Microsoft,OEM}/  every FeatureManifest found on the image");
            report.AppendLine("FeatureManifests/index.tsv         manifest inventory (size, sha256, referenced flag)");
            report.AppendLine("FeatureManifests/feature_map.tsv   OEMInput feature -> manifest -> package attribution");
            report.AppendLine("FeatureManifests/Reconstructed/    feature manifests rebuilt from the image (sections of the aggregate");
            report.AppendLine("                                   manifest, or synthetic lists of provisioning packages)");
            report.AppendLine("ReferencedFMs/<canonical path>/     every OEMInput <AdditionalFM>, mirrored to the path it was referenced by");
            report.AppendLine("ReferencedFMs/referenced.tsv       <AdditionalFM> resolution table (found / reconstructed / missing)");
            report.AppendLine("Content/Xap/<partition>/           legacy XAP applications and their licenses (plain files, not packages)");
            report.AppendLine("Content/Provisioning/              .ppkg provisioning / customization packages of the image");
            report.AppendLine("Content/ImagingHives/              imaging hives cabinet used by imageapp");
            report.AppendLine("Partitions/<name>/info.txt         partition metadata");
            report.AppendLine("Partitions/<name>/files.tsv        full file listing of the partition");
            report.AppendLine("Partitions/<name>.img              raw partition image (only with --dump-partitions)");
            report.AppendLine("Inventory/packages.tsv             declared CBS / SPKG / Driver / Appx / Xap / provisioning packages and their output status");
            report.AppendLine("DriveX/... and %AKROOT%/...        rebuilt packages at the paths OEMInput expects");
            report.AppendLine("build.log                          full build log");
            report.AppendLine("```");
            report.AppendLine();

            File.WriteAllText(Path.Combine(outputFolder, "ExportReport.md"), report.ToString(), Utf8NoBom);

            Logging.Log($"Export report written to {Path.Combine(outputFolder, "ExportReport.md")}");
        }

        private static void ExportOemInput(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                if (!SafeFileExists(fileSystem, OemInputPath))
                {
                    continue;
                }

                string destination = Path.Combine(outputFolder, "OEMInput.xml");

                if (!File.Exists(destination))
                {
                    CopyFileOut(fileSystem, OemInputPath, destination);
                }

                result.OemInputSource = $"{partition.Name}:{OemInputPath}";
                return;
            }
        }

        private static void ExportUpdateHistory(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                foreach (string directory in new[] { ImageUpdateDir, DuSharedDir })
                {
                    if (!SafeDirExists(fileSystem, directory))
                    {
                        continue;
                    }

                    string[] files;

                    try
                    {
                        files = [.. fileSystem.GetFiles(directory, "UpdateHistory.xml", SearchOption.AllDirectories)];
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Failed to enumerate {directory} on {partition.Name}: {ex.Message}");
                        continue;
                    }

                    foreach (string file in files)
                    {
                        result.UpdateHistoryCandidates.Add($"{partition.Name}:{file}");

                        if (result.UpdateHistorySource != null)
                        {
                            continue;
                        }

                        try
                        {
                            CopyFileOut(fileSystem, file, Path.Combine(outputFolder, "UpdateHistory.xml"));
                            result.UpdateHistorySource = $"{partition.Name}:{file}";
                        }
                        catch (Exception ex)
                        {
                            result.Warnings.Add($"Failed to copy {file} from {partition.Name}: {ex.Message}");
                        }
                    }
                }
            }
        }

        private static void ExportFeatureManifests(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            HashSet<string> referenced = GetReferencedFeatureManifestNames(disks);

            StringBuilder index = new("Vendor\tFileName\tSize\tSha256\tReferencedByOEMInput\tPartition\tSourcePath\n");

            string root = Path.Combine(outputFolder, "FeatureManifests");

            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                foreach (string vendor in FmVendors)
                {
                    string directory = $@"{ImageUpdateDir}\FeatureManifest\{vendor}";

                    if (!SafeDirExists(fileSystem, directory))
                    {
                        continue;
                    }

                    string[] files;

                    try
                    {
                        files = [.. fileSystem.GetFiles(directory, "*.xml", SearchOption.TopDirectoryOnly)];
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Failed to enumerate {directory} on {partition.Name}: {ex.Message}");
                        continue;
                    }

                    foreach (string file in files)
                    {
                        string fileName = Path.GetFileName(file);
                        string destinationDirectory = Path.Combine(root, vendor);
                        string destination = Path.Combine(destinationDirectory, fileName);

                        try
                        {
                            Directory.CreateDirectory(destinationDirectory);

                            if (!File.Exists(destination))
                            {
                                CopyFileOut(fileSystem, file, destination);
                            }

                            bool isReferenced = referenced.Contains(fileName);

                            index.Append(vendor).Append('\t')
                                 .Append(fileName).Append('\t')
                                 .Append(new FileInfo(destination).Length).Append('\t')
                                 .Append(Sha256(destination)).Append('\t')
                                 .Append(isReferenced ? "yes" : "no").Append('\t')
                                 .Append(partition.Name).Append('\t')
                                 .Append(file).Append('\n');

                            result.FeatureManifestCount++;

                            if (isReferenced)
                            {
                                result.FeatureManifestReferenced++;
                            }
                            else
                            {
                                result.FeatureManifestUnreferenced++;
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Warnings.Add($"Failed to export feature manifest {fileName} from {partition.Name}: {ex.Message}");
                        }
                    }
                }
            }

            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "index.tsv"), index.ToString(), Utf8NoBom);

            Logging.Log($"Exported {result.FeatureManifestCount} feature manifest file(s) ({result.FeatureManifestReferenced} referenced by OEMInput).");
        }

        private static void ExportPartitions(IEnumerable<IDisk> disks, string outputFolder, ExportOptions options, ExportResult result)
        {
            string root = Path.Combine(outputFolder, "Partitions");
            Directory.CreateDirectory(root);

            HashSet<string> usedNames = [];

            int diskIndex = 0;

            foreach (IDisk disk in disks)
            {
                foreach (IPartition partition in disk.Partitions)
                {
                    IFileSystem? fileSystem = partition.FileSystem;

                    PartitionStat stat = new()
                    {
                        Disk = $"Disk {diskIndex}",
                        Name = CleanName(partition.Name),
                        Id = partition.ID,
                        Type = partition.Type,
                        Size = partition.Size,
                        FileSystem = fileSystem == null ? "none" : fileSystem.GetType().Name
                    };

                    string folderName = stat.Name;

                    if (!usedNames.Add(folderName))
                    {
                        int suffix = 2;

                        while (!usedNames.Add($"{folderName}_{suffix}"))
                        {
                            suffix++;
                        }

                        folderName = $"{folderName}_{suffix}";
                    }

                    string directory = Path.Combine(root, folderName);
                    Directory.CreateDirectory(directory);

                    if (fileSystem != null)
                    {
                        AddRole(fileSystem, stat, OemInputPath, "OEMInput");
                        AddRole(fileSystem, stat, @"Windows\servicing\Packages", "CBS source");
                        AddRole(fileSystem, stat, @"Windows\Packages\DsmFiles", "SPKG source");
                        AddRole(fileSystem, stat, @"Windows\System32\DriverStore\FileRepository", "Driver source");
                        AddRole(fileSystem, stat, @"Windows\ImageUpdate\FeatureManifest", "FeatureManifests");
                        AddRole(fileSystem, stat, "UpdateOS.wim", "UpdateOS");
                        AddRole(fileSystem, stat, @"PROGRAMS\UpdateOS", "UpdateOS");

                        if (SafeDirExists(fileSystem, "WindowsApps") && SafeDirExists(fileSystem, "AppData"))
                        {
                            stat.Roles.Add("PreInstalled/Appx");
                        }

                        if (options.IncludeFileLists)
                        {
                            StringBuilder files = new("Path\tSize\tLastWriteTimeUtc\n");

                            Walk(fileSystem, "", files, stat, 0);

                            File.WriteAllText(Path.Combine(directory, "files.tsv"), files.ToString(), Utf8NoBom);
                        }

                    }

                    // Raw dumps are written for every partition, including the ones whose file system we
                    // cannot read (MODEM, DSP, UEFI, backups...): a phone image is not complete without them.
                    if (options.DumpPartitions && partition.Stream != null)
                    {
                        string imagePath = Path.Combine(root, $"{folderName}.img");

                        FileInfo existing = new(imagePath);

                        if (existing.Exists && existing.Length == partition.Size)
                        {
                            // Repeated exports into the same folder must not re-read tens of gigabytes for nothing.
                            stat.Dumped = true;
                        }
                        else
                        {
                            try
                            {
                                DumpPartition(partition, imagePath);
                                stat.Dumped = true;
                            }
                            catch (Exception ex)
                            {
                                result.Warnings.Add($"Failed to dump partition {partition.Name}: {ex.Message}");
                            }
                        }
                    }

                    File.WriteAllText(Path.Combine(directory, "info.txt"), DescribePartition(stat), Utf8NoBom);

                    result.Partitions.Add(stat);
                }

                diskIndex++;
            }
        }

        private static void ExportPackageInventory(IEnumerable<IDisk> disks, string outputFolder, UpdateHistory.UpdateHistory? updateHistory, ExportResult result)
        {
            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                string partitionName = CleanName(partition.Name);

                if (SafeDirExists(fileSystem, @"Windows\servicing\Packages"))
                {
                    EnumerateCbs(fileSystem, partitionName, updateHistory, result);
                }

                if (SafeDirExists(fileSystem, @"Windows\Packages\DsmFiles"))
                {
                    EnumerateSpkg(fileSystem, partitionName, updateHistory, result);
                }

                if (SafeDirExists(fileSystem, @"Windows\System32\DriverStore\FileRepository"))
                {
                    EnumerateDrivers(fileSystem, partitionName, updateHistory, result);
                }

                if (SafeDirExists(fileSystem, "WindowsApps") && SafeDirExists(fileSystem, "AppData"))
                {
                    EnumerateAppx(fileSystem, partitionName, outputFolder, result);
                }
            }

            Logging.Log($"Package inventory: {result.Packages.Count} declared package(s).");
        }

        /// <summary>
        /// Copies the loose payload of the image that is not part of any package container: legacy XAP
        /// applications (Data:SharedData\Multivariant\Apps), provisioning packages (.ppkg) and the
        /// imaging hives used by imageapp. These are invisible to the CBS / SPKG / Driver / Appx builders
        /// because they are plain files rather than servicing packages.
        /// </summary>
        private static void ExportLooseContent(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            foreach ((IPartition partition, IFileSystem fileSystem) in Partitions(disks))
            {
                string partitionName = CleanName(partition.Name);

                ExportLooseFiles(
                    fileSystem,
                    partitionName,
                    @"SharedData\Multivariant\Apps",
                    ["*.xap", "*_License.xml"],
                    outputFolder,
                    Path.Combine("Content", "Xap", partitionName),
                    "Xap",
                    result);

                ExportLooseFiles(
                    fileSystem,
                    partitionName,
                    @"Windows\Provisioning\PACKAGES",
                    ["*.ppkg"],
                    outputFolder,
                    Path.Combine("Content", "Provisioning"),
                    "Provisioning",
                    result);

                ExportLooseFiles(
                    fileSystem,
                    partitionName,
                    @"PROGRAMS\LockdownMigrator",
                    ["*.ppkg"],
                    outputFolder,
                    Path.Combine("Content", "Provisioning"),
                    "Provisioning",
                    result);

                ExportLooseFiles(
                    fileSystem,
                    partitionName,
                    @"Windows\ImageUpdate\ImagingHives",
                    ["*.cab"],
                    outputFolder,
                    Path.Combine("Content", "ImagingHives"),
                    "ImagingHive",
                    result);
            }
        }

        private static void ExportLooseFiles(
            IFileSystem fileSystem,
            string partitionName,
            string imageFolder,
            string[] patterns,
            string outputFolder,
            string destinationFolder,
            string type,
            ExportResult result)
        {
            if (!SafeDirExists(fileSystem, imageFolder))
            {
                return;
            }

            foreach (string pattern in patterns)
            {
                List<string> files;

                try
                {
                    files = [.. fileSystem.GetFilesWithNtfsIssueWorkaround(imageFolder, pattern, SearchOption.TopDirectoryOnly)];
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to enumerate {imageFolder}\\{pattern} on {partitionName}: {ex.Message}");
                    continue;
                }

                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);

                    // Licenses accompany the XAP payload; they are kept next to it instead of being
                    // reported as their own package.
                    bool isLicense = name.EndsWith("_License.xml", StringComparison.OrdinalIgnoreCase);
                    string destination = Path.Combine(outputFolder, destinationFolder, name);

                    try
                    {
                        CopyFileOut(fileSystem, file, destination);

                        result.Packages.Add(new PackageStat
                        {
                            Type = isLicense ? "XapLicense" : type,
                            Partition = partitionName,
                            Name = Path.GetFileNameWithoutExtension(name),
                            SourcePath = partitionName + @":" + file,
                            TargetPath = destination,
                            Notes = isLicense ? "license for the XAP app next to it" : ""
                        });
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Failed to copy {partitionName}:{file}: {ex.Message}");
                    }
                }
            }
        }

        private static void EnumerateCbs(IFileSystem fileSystem, string partitionName, UpdateHistory.UpdateHistory? updateHistory, ExportResult result)
        {
            string[] manifests;

            try
            {
                manifests = [.. fileSystem.GetFilesWithNtfsIssueWorkaround(@"Windows\servicing\Packages", "*.mum", SearchOption.TopDirectoryOnly)];
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Failed to enumerate CBS packages on {partitionName}: {ex.Message}");
                return;
            }

            XmlSerializer serializer = new(typeof(XmlMum.Assembly));

            foreach (string manifest in manifests)
            {
                try
                {
                    string sourcePath = manifest;

                    XmlMum.Assembly mum;

                    using (Stream stream = fileSystem.OpenFile(manifest, FileMode.Open, FileAccess.Read))
                    {
                        mum = (XmlMum.Assembly)serializer.Deserialize(stream)!;
                    }

                    string name = mum.AssemblyIdentity.Name ?? "";
                    string language = mum.AssemblyIdentity.Language ?? "";
                    string architecture = mum.AssemblyIdentity.ProcessorArchitecture ?? "";

                    (string _, string cabFile) = BuildMetadataHandler.GetPackageNamingForCBS(mum, updateHistory);

                    if (string.IsNullOrEmpty(cabFile))
                    {
                        string packageName = name.Replace($"_{language}", "", StringComparison.InvariantCultureIgnoreCase);

                        if (!packageName.Contains("InboxCompDB"))
                        {
                            packageName = $"{packageName}~{mum.AssemblyIdentity.PublicKeyToken.Replace("628844477771337a", "31bf3856ad364e35", StringComparison.InvariantCultureIgnoreCase)}~{architecture}~{(language == "neutral" ? "" : language)}~";
                        }

                        cabFile = Path.Combine(mum.Package.TargetPartition is { Length: > 0 } target ? CleanName(target) : partitionName, $"{packageName}.cab");
                    }

                    // UpdateHistory records the original container of every package (PackageFile extension).
                    // Mobile images mix .cab (CBS) and .spkg (SPKG) containers, and both are described by a
                    // .mum in Windows\servicing\Packages, so the container type has to come from UpdateHistory.
                    bool spkgContainer = cabFile.EndsWith(".spkg", StringComparison.OrdinalIgnoreCase);

                    result.Packages.Add(new PackageStat
                    {
                        Type = spkgContainer ? "SPKG" : "CBS",
                        Partition = partitionName,
                        Name = name,
                        Architecture = architecture,
                        Version = mum.AssemblyIdentity.Version ?? "",
                        Language = language,
                        SourcePath = partitionName + @":" + sourcePath,
                        TargetPath = cabFile,
                        Notes = spkgContainer
                            ? "original container was .spkg; the image carries no DSM, payload is rebuilt from the CBS manifest"
                            : ""
                    });
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to read CBS manifest {manifest} on {partitionName}: {ex.Message}");
                }
            }
        }

        private static void EnumerateSpkg(IFileSystem fileSystem, string partitionName, UpdateHistory.UpdateHistory? updateHistory, ExportResult result)
        {
            string[] manifests;

            try
            {
                manifests = [.. fileSystem.GetFilesWithNtfsIssueWorkaround(@"Windows\Packages\DsmFiles", "*.xml", SearchOption.TopDirectoryOnly)];
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Failed to enumerate SPKG packages on {partitionName}: {ex.Message}");
                return;
            }

            XmlSerializer serializer = new(typeof(XmlDsm.Package));

            foreach (string manifest in manifests)
            {
                try
                {
                    XmlDsm.Package dsm;

                    try
                    {
                        using Stream decompressed = fileSystem.OpenFileAndDecompressAsGZip(manifest);
                        dsm = (XmlDsm.Package)serializer.Deserialize(decompressed)!;
                    }
                    catch (InvalidDataException)
                    {
                        using Stream stream = fileSystem.OpenFile(manifest, FileMode.Open, FileAccess.Read);
                        dsm = (XmlDsm.Package)serializer.Deserialize(stream)!;
                    }

                    (string _, string cabFile) = BuildMetadataHandler.GetPackageNamingForSPKG(dsm, updateHistory);

                    if (string.IsNullOrEmpty(cabFile))
                    {
                        string componentName = SPKGBuilder.GetSPKGComponentName(dsm);
                        string partition = string.IsNullOrEmpty(dsm.Partition) ? partitionName : CleanName(dsm.Partition);

                        cabFile = Path.Combine(partition, $"{componentName}.spkg");
                    }

                    result.Packages.Add(new PackageStat
                    {
                        Type = "SPKG",
                        Partition = partitionName,
                        Name = $"{dsm.Identity.Owner}.{dsm.Identity.Component}",
                        Architecture = dsm.CpuType ?? "",
                        Version = dsm.Identity.Version == null ? "" : $"{dsm.Identity.Version.Major}.{dsm.Identity.Version.Minor}.{dsm.Identity.Version.QFE}.{dsm.Identity.Version.Build}",
                        Language = dsm.Culture ?? "",
                        SourcePath = partitionName + @":" + manifest,
                        TargetPath = cabFile
                    });
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to read SPKG manifest {manifest} on {partitionName}: {ex.Message}");
                }
            }
        }

        private static void EnumerateDrivers(IFileSystem fileSystem, string partitionName, UpdateHistory.UpdateHistory? updateHistory, ExportResult result)
        {
            string[] infs;

            try
            {
                infs = [.. fileSystem.GetFilesWithNtfsIssueWorkaround(@"Windows\System32\DriverStore\FileRepository", "*.inf", SearchOption.AllDirectories)];
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Failed to enumerate drivers on {partitionName}: {ex.Message}");
                return;
            }

            foreach (string inf in infs)
            {
                try
                {
                    (string _, string cabFile) = BuildMetadataHandler.GetPackageNamingForINF(inf, updateHistory);

                    if (string.IsNullOrEmpty(cabFile))
                    {
                        cabFile = Path.Combine(partitionName, $"{Path.GetFileNameWithoutExtension(inf)}.cab");
                    }

                    result.Packages.Add(new PackageStat
                    {
                        Type = "Driver",
                        Partition = partitionName,
                        Name = Path.GetFileNameWithoutExtension(inf),
                        SourcePath = partitionName + @":" + inf,
                        TargetPath = cabFile
                    });
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to resolve driver {inf} on {partitionName}: {ex.Message}");
                }
            }
        }

        private static void EnumerateAppx(IFileSystem fileSystem, string partitionName, string outputFolder, ExportResult result)
        {
            string[] folders;

            try
            {
                folders = [.. fileSystem.GetDirectories("WindowsApps", "*", SearchOption.TopDirectoryOnly)];
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Failed to enumerate WindowsApps on {partitionName}: {ex.Message}");
                return;
            }

            foreach (string folder in folders)
            {
                string folderName = Path.GetFileName(folder);

                if (folderName.Equals("deleted", StringComparison.InvariantCultureIgnoreCase))
                {
                    continue;
                }

                string[] parts = folderName.Split('_');

                result.Packages.Add(new PackageStat
                {
                    Type = "Appx",
                    Partition = partitionName,
                    Name = parts.Length > 0 ? parts[0] : folderName,
                    Architecture = parts.Length >= 3 ? parts[^3] : "",
                    Version = parts.Length >= 2 ? parts[1] : "",
                    SourcePath = partitionName + @":" + folder,
                    TargetPath = Path.Combine(outputFolder, "PreInstalled", "Apps", folderName)
                });
            }
        }

        private static HashSet<string> GetReferencedFeatureManifestNames(IEnumerable<IDisk> disks)
        {
            HashSet<string> referenced = new(StringComparer.InvariantCultureIgnoreCase);

            string? content = BuildMetadataHandler.GetOEMInputContent(disks);

            if (content == null)
            {
                return referenced;
            }

            foreach (string line in content.Split('\n'))
            {
                if (!line.Contains("<AdditionalFM>", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string candidate in new[] { line.Split('>')[1].Split('<')[0] })
                {
                    referenced.Add(Path.GetFileName(candidate.Trim()));
                }
            }

            return referenced;
        }

        private static readonly string[] GenericFeatureTokens =
            ["DRIVERS", "DRIVER", "PACKAGE", "PACKAGES", "SETTINGS", "FEATURE", "DEFAULT", "IMAGE", "CUSTOMIZATION", "CORE", "TOOLS", "TOOLKIT"];

        /// <summary>
        /// Resolves every <c>&lt;AdditionalFM&gt;</c> OEMInput declares to a real file, mirrors the result to the
        /// canonical build-time path it was referenced by (e.g. <c>%AKROOT%\FMFiles\arm\Foo.xml</c> becomes
        /// <c>ReferencedFMs\AKROOT\FMFiles\arm\Foo.xml</c>) and, when the image genuinely does not carry the file,
        /// reconstructs it from the packages installed in the image. The resolution table lands in
        /// <c>ReferencedFMs\referenced.tsv</c>.
        /// </summary>
        private static void ExportReferencedFeatureManifests(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            string? content = BuildMetadataHandler.GetOEMInputContent(disks);

            if (content == null)
            {
                return;
            }

            List<string> references = GetAdditionalFeatureManifests(content);

            CollectOemInputFeatures(content, result);

            if (references.Count == 0)
            {
                return;
            }

            string root = Path.Combine(outputFolder, "ReferencedFMs");
            Directory.CreateDirectory(root);

            StringBuilder index = new("OEMInputPath\tMirroredPath\tFileName\tStatus\tSize\tSha256\tSourcePartition\tSourcePath\tOutputPath\tNotes\n");

            foreach (string reference in references)
            {
                string fileName = Path.GetFileName(reference.Replace('/', '\\'));
                string mirror = MacroMirrorPath(reference);

                if (string.IsNullOrEmpty(fileName))
                {
                    continue;
                }

                if (TryLocateImageFile(disks, fileName, out IPartition? partition, out IFileSystem? fileSystem, out string imagePath))
                {
                    string destination = Path.Combine(root, mirror);

                    try
                    {
                        CopyFileOut(fileSystem!, imagePath, destination);

                        index.Append(reference).Append('\t')
                             .Append(mirror).Append('\t')
                             .Append(fileName).Append('\t')
                             .Append("found-in-image").Append('\t')
                             .Append(new FileInfo(destination).Length).Append('\t')
                             .Append(Sha256(destination)).Append('\t')
                             .Append(partition!.Name).Append('\t')
                             .Append(imagePath).Append('\t')
                             .Append(destination).Append('\t')
                             .Append("copied from the image").Append('\n');

                        result.ReferencedFeatureManifestResolved++;
                        continue;
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Failed to mirror feature manifest {fileName} from {partition?.Name}:{imagePath}: {ex.Message}");
                    }
                }

                // Not on the image: this usually means the manifest came from a build-time source tree
                // (e.g. %BSPSRC_DIR%) rather than from a package that ended up in the image.
                result.MissingFeatureManifests.Add(reference);
                result.Warnings.Add($"OEMInput references '{reference}' but no file named '{fileName}' exists in the image.");

                string note;
                string status = "missing";
                string reconstructedPath = "";
                string mirroredPath = Path.Combine(root, mirror);
                string outputPath = "";

                try
                {
                    string? mirroredDirectory = Path.GetDirectoryName(mirroredPath);

                    if (!string.IsNullOrEmpty(mirroredDirectory))
                    {
                        Directory.CreateDirectory(mirroredDirectory);
                    }
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to create the mirrored feature manifest folder for {fileName}: {ex.Message}");
                }

                string? reconstructionNote = null;

                if (TryReconstructFeatureManifest(outputFolder, fileName, result, out reconstructedPath))
                {
                    reconstructionNote = "not present in the image; reconstructed from the packages installed in the image";
                }
                else if (TrySplitAggregateFeatureManifest(outputFolder, fileName, result, out reconstructedPath))
                {
                    reconstructionNote = "not present in the image as a file; section(s) recovered from the aggregate feature manifest of the image";
                }
                else if (TryWriteSyntheticProvisioningManifest(outputFolder, fileName, result, out reconstructedPath))
                {
                    reconstructionNote = "SYNTHETIC: manifest content is not in the image; the provisioning packages found in the image are listed";
                }

                if (reconstructionNote != null)
                {
                    result.ReferencedFeatureManifestReconstructed++;
                    status = "reconstructed";
                    note = reconstructionNote;

                    // Mirror the reconstruction to the exact path OEMInput references, so the
                    // referenced manifest layout is complete even though the original is gone.
                    try
                    {
                        File.Copy(reconstructedPath, mirroredPath, true);
                        outputPath = mirroredPath;
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"Failed to mirror the reconstructed feature manifest {fileName}: {ex.Message}");
                        outputPath = reconstructedPath;
                    }
                }
                else
                {
                    note = "not present in the image and could not be reconstructed";
                    outputPath = reconstructedPath;
                }

                try
                {
                    string noteSuffix = status == "reconstructed" ? ".RECONSTRUCTED.txt" : ".NOT_FOUND.txt";

                    File.WriteAllText(mirroredPath + noteSuffix, BuildMissingFeatureManifestNote(reference, mirror, fileName, reconstructedPath, status), Utf8NoBom);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to write the missing feature manifest note for {fileName}: {ex.Message}");
                }

                long mirroredSize = 0;
                string mirroredSha = "";

                try
                {
                    if (File.Exists(mirroredPath))
                    {
                        mirroredSize = new FileInfo(mirroredPath).Length;
                        mirroredSha = Sha256(mirroredPath);
                    }
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Failed to hash the mirrored feature manifest for {fileName}: {ex.Message}");
                }

                index.Append(reference).Append('\t')
                     .Append(mirror).Append('\t')
                     .Append(fileName).Append('\t')
                     .Append(status).Append('\t')
                     .Append(mirroredSize).Append('\t')
                     .Append(mirroredSha).Append('\t')
                     .Append("(none)").Append('\t')
                     .Append("(not present in image)").Append('\t')
                     .Append(outputPath).Append('\t')
                     .Append(note).Append('\n');
            }

            File.WriteAllText(Path.Combine(root, "referenced.tsv"), index.ToString(), Utf8NoBom);

            Logging.Log($"OEMInput referenced feature manifests: {result.ReferencedFeatureManifestResolved} found in the image, "
                      + $"{result.ReferencedFeatureManifestReconstructed} reconstructed from the installed packages, "
                      + $"{result.MissingFeatureManifests.Count - result.ReferencedFeatureManifestReconstructed} without a reconstruction.");
        }

        private static List<string> GetAdditionalFeatureManifests(string content)
        {
            List<string> references = [];

            try
            {
                XDocument document = XDocument.Parse(content);

                foreach (XElement element in document.Descendants().Where(x => x.Name.LocalName == "AdditionalFM"))
                {
                    string value = element.Value.Trim();

                    if (value.Length > 0 && !references.Contains(value, StringComparer.InvariantCultureIgnoreCase))
                    {
                        references.Add(value);
                    }
                }
            }
            catch (XmlException)
            {
                foreach (string line in content.Split('\n'))
                {
                    int start = line.IndexOf("<AdditionalFM>", StringComparison.OrdinalIgnoreCase);
                    int end = line.IndexOf("</AdditionalFM>", StringComparison.OrdinalIgnoreCase);

                    if (start >= 0 && end > start)
                    {
                        string value = line[(start + "<AdditionalFM>".Length)..end].Trim();

                        if (value.Length > 0 && !references.Contains(value, StringComparer.InvariantCultureIgnoreCase))
                        {
                            references.Add(value);
                        }
                    }
                }
            }

            return references;
        }

        private static void CollectOemInputFeatures(string content, ExportResult result)
        {
            try
            {
                XDocument document = XDocument.Parse(content);
                XElement? features = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "Features");

                if (features == null)
                {
                    return;
                }

                foreach (XElement section in features.Elements())
                {
                    bool isMicrosoft = section.Name.LocalName.Equals("Microsoft", StringComparison.InvariantCultureIgnoreCase);

                    foreach (XElement feature in section.Elements().Where(x => x.Name.LocalName == "Feature"))
                    {
                        string name = feature.Value.Trim();

                        if (name.Length == 0)
                        {
                            continue;
                        }

                        List<string> target = isMicrosoft ? result.MicrosoftFeatures : result.OemFeatures;

                        if (!target.Contains(name, StringComparer.InvariantCultureIgnoreCase))
                        {
                            target.Add(name);
                        }
                    }
                }
            }
            catch (XmlException)
            {
                result.Warnings.Add("OEMInput.xml is not well formed; OEMInput features could not be parsed.");
            }

            result.OemInputFeatureCount = result.MicrosoftFeatures.Count + result.OemFeatures.Count;
        }

        private static string MacroMirrorPath(string reference)
        {
            string normalized = reference.Replace('/', '\\').Trim();
            normalized = Regex.Replace(normalized, "%([^%]+)%", "$1");
            normalized = Regex.Replace(normalized, @"\$\(([^)]+)\)", "_$1");
            normalized = normalized.TrimStart('\\');

            StringBuilder builder = new(normalized.Length);

            foreach (string segment in normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\\');
                }

                builder.Append(CleanName(segment));
            }

            return builder.ToString();
        }

        private static bool TryLocateImageFile(IEnumerable<IDisk> disks, string fileName, out IPartition? partition, out IFileSystem? fileSystem, out string path)
        {
            partition = null;
            fileSystem = null;
            path = "";

            foreach ((IPartition candidatePartition, IFileSystem candidateFileSystem) in Partitions(disks))
            {
                foreach (string vendor in FmVendors)
                {
                    string candidate = $@"{ImageUpdateDir}\FeatureManifest\{vendor}\{fileName}";

                    if (SafeFileExists(candidateFileSystem, candidate))
                    {
                        partition = candidatePartition;
                        fileSystem = candidateFileSystem;
                        path = candidate;
                        return true;
                    }
                }
            }

            string[] directories = [@"Windows\Packages", ImageUpdateDir, ""];

            foreach ((IPartition candidatePartition, IFileSystem candidateFileSystem) in Partitions(disks))
            {
                foreach (string directory in directories)
                {
                    string[] hits;

                    try
                    {
                        hits = [.. candidateFileSystem.GetFiles(directory, fileName, SearchOption.AllDirectories)];
                    }
                    catch
                    {
                        continue;
                    }

                    if (hits.Length > 0)
                    {
                        partition = candidatePartition;
                        fileSystem = candidateFileSystem;
                        path = hits[0];
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Builds a stand in feature manifest for a manifest OEMInput references but the image does not carry.
        /// The OEM features of the OEMInput that no manifest in the image defines are attributed to the packages
        /// actually installed in the image whose name shares a significant token with the feature name.
        /// </summary>
        private static bool TryReconstructFeatureManifest(string outputFolder, string fileName, ExportResult result, out string outputPath)
        {
            outputPath = "";

            if (result.OemFeatures.Count == 0 || result.Packages.Count == 0)
            {
                return false;
            }

            List<(string Feature, string Package)> attributed = ComputeOemFeatureAttribution(result);

            if (attributed.Count == 0)
            {
                return false;
            }

            List<string> unattributed = GetUnattributedOemPackages(result, attributed);

            // OEMInput <Device> and <SOC> are resolved through the DeviceLayoutPackages and
            // OEMDevicePlatformPackages sections of the BSP feature manifest, not through feature IDs, so the
            // packages that carry those roles are listed there instead of under <Features><OEM>.
            List<string> attributedPackages = attributed.Select(x => x.Package).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string? deviceLayoutPackage = attributedPackages.FirstOrDefault(x => x.Contains("DeviceLayout", StringComparison.OrdinalIgnoreCase));
            string? devicePlatformPackage = attributedPackages.FirstOrDefault(x => x.Contains("OEMDevicePlatform", StringComparison.OrdinalIgnoreCase));

            StringBuilder xml = new();

            xml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            xml.AppendLine("<!--");
            xml.AppendLine("  RECONSTRUCTED by MobilePackageGen.");
            xml.AppendLine($"  Original file: {fileName}");
            xml.AppendLine("  This feature manifest was referenced by OEMInput <AdditionalFMs> but is not present anywhere in");
            xml.AppendLine("  the image (it normally comes from a build time source tree such as %BSPSRC_DIR%). The image does");
            xml.AppendLine("  not carry the manifest, but it does carry the packages the manifest used to select:");
            xml.AppendLine($"  {attributed.Count} package(s) installed in this image are attributed to the OEM feature(s) below,");
            xml.AppendLine("  using the OEM feature IDs from OEMInput and the package names found in Windows\\servicing\\Packages.");
            xml.AppendLine("  Package identity (owner/component/version/architecture) comes from the .mum files of the image.");
            xml.AppendLine("  Treat this as a reconstruction, not as the original BSP manifest.");

            if (deviceLayoutPackage != null || devicePlatformPackage != null)
            {
                xml.AppendLine("  The packages whose names carry the DeviceLayout / OEMDevicePlatform roles are listed in the");
                xml.AppendLine("  DeviceLayoutPackages / OEMDevicePlatformPackages sections (that is how OEMInput <SOC> and");
                xml.AppendLine("  <Device> are resolved); the remaining packages are listed under <Features><OEM>.");
            }

            if (unattributed.Count > 0)
            {
                xml.AppendLine($"  {unattributed.Count} other non-Microsoft package(s) of the image could not be attributed to these");
                xml.AppendLine("  feature IDs and are listed in FeatureManifests\\unattributed_packages.tsv instead.");
            }

            xml.AppendLine("  The package files of this manifest were recorded by the image under an absolute build path");
            xml.AppendLine("  (DriveC\\IoT-ADK-AddOnKit\\Build\\arm\\pkgs\\<name>.cab); the copy path below follows the Microsoft FM");
            xml.AppendLine("  convention of the manifests that are part of this image. FeatureIdentifierPackage=\"true\" mirrors that");
            xml.AppendLine("  same convention, where such package entries also appear in the image's own manifests.");
            xml.AppendLine("-->");
            xml.AppendLine("<FeatureManifest xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns=\"http://schemas.microsoft.com/embedded/2004/10/ImageUpdate\">");
            xml.AppendLine("  <BasePackages />");
            xml.AppendLine("  <ReleasePackages />");

            if (deviceLayoutPackage != null)
            {
                xml.AppendLine("  <DeviceLayoutPackages>");
                xml.AppendLine("    <PackageFile Path=\"$(mspackageroot)\\Retail\\$(cputype)\\$(buildtype)\" Name=\""
                               + XmlEscape(deviceLayoutPackage) + ".cab\" />");
                xml.AppendLine("  </DeviceLayoutPackages>");
            }

            if (devicePlatformPackage != null)
            {
                xml.AppendLine("  <OEMDevicePlatformPackages>");
                xml.AppendLine("    <PackageFile Path=\"$(mspackageroot)\\Retail\\$(cputype)\\$(buildtype)\" Name=\""
                               + XmlEscape(devicePlatformPackage) + ".cab\" />");
                xml.AppendLine("  </OEMDevicePlatformPackages>");
            }

            xml.AppendLine("  <Features>");
            xml.AppendLine("    <OEM>");

            foreach (string feature in result.OemFeatures)
            {
                foreach ((string attributedFeature, string package) in attributed.Where(x => x.Feature == feature))
                {
                    if (string.Equals(package, deviceLayoutPackage, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(package, devicePlatformPackage, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    xml.AppendLine("      <PackageFile Path=\"$(mspackageroot)\\Retail\\$(cputype)\\$(buildtype)\" Name=\""
                                   + XmlEscape(package) + ".cab\" FeatureIdentifierPackage=\"true\">");
                    xml.AppendLine("        <FeatureIDs>");
                    xml.AppendLine("          <FeatureID>" + XmlEscape(attributedFeature) + "</FeatureID>");
                    xml.AppendLine("        </FeatureIDs>");
                    xml.AppendLine("      </PackageFile>");
                }
            }

            xml.AppendLine("    </OEM>");
            xml.AppendLine("  </Features>");
            xml.AppendLine("</FeatureManifest>");

            string directory = Path.Combine(outputFolder, "FeatureManifests", "OEM");
            Directory.CreateDirectory(directory);

            outputPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(fileName) + ".reconstructed.xml");
            File.WriteAllText(outputPath, xml.ToString(), Utf8NoBom);

            Logging.Log($"Reconstructed missing feature manifest {fileName} ({attributed.Count} package attribution(s)) -> {outputPath}", LoggingLevel.Warning);

            return true;
        }

        private static readonly XNamespace ImageUpdateNamespace = "http://schemas.microsoft.com/embedded/2004/10/ImageUpdate";

        /// <summary>
        /// Mobile images merge every build time feature manifest of the product into one aggregate manifest
        /// (e.g. MicrosoftPhoneFM.xml) and ship only that merged copy. When OEMInput still references the
        /// individual build inputs (BasePackages.xml, ReleasePackages_Test.xml, SOCPackages.xml, ...), the
        /// original section of each input can be recovered from the merged manifest that did end up in the
        /// image. This method rebuilds the requested file from those sections.
        /// </summary>
        private static bool TrySplitAggregateFeatureManifest(string outputFolder, string fileName, ExportResult result, out string outputPath)
        {
            outputPath = "";

            string featureManifestDirectory = Path.Combine(outputFolder, "FeatureManifests", "Microsoft");

            if (!Directory.Exists(featureManifestDirectory))
            {
                return false;
            }

            string baseName = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();

            string[]? wanted = baseName switch
            {
                "basepackages" => ["BasePackages"],
                "releasepackages" or "releasepackages_test" or "releasepackages_prod" => ["ReleasePackages", "PrereleasePackages"],
                "devicespecificpackages" or "devicespecific" => ["DeviceLayoutPackages", "SpeechPackages", "KeyboardPackages"],
                "socpackages" or "soc" => ["SOCPackages"],
                "features" => ["Features"],
                _ => null
            };

            if (wanted == null)
            {
                return false;
            }

            string? aggregate = null;
            List<XElement> sections = [];

            foreach (string candidate in Directory.GetFiles(featureManifestDirectory, "*.xml"))
            {
                try
                {
                    XDocument document = XDocument.Load(candidate);

                    if (document.Root == null)
                    {
                        continue;
                    }

                    List<XElement> found = [];

                    foreach (string sectionName in wanted)
                    {
                        XElement? section = document.Root.Element(ImageUpdateNamespace + sectionName);

                        if (section != null && section.HasElements)
                        {
                            found.Add(section);
                        }
                    }

                    if (found.Count > 0)
                    {
                        aggregate = Path.GetFileName(candidate);
                        sections = found;
                        break;
                    }
                }
                catch
                {
                    // A manifest that cannot be parsed is simply not a split candidate.
                }
            }

            if (aggregate == null || sections.Count == 0)
            {
                return false;
            }

            StringBuilder xml = new();

            xml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            xml.AppendLine("<!--");
            xml.AppendLine("  RECONSTRUCTED by MobilePackageGen by splitting the aggregate feature manifest of the image.");
            xml.AppendLine($"  Requested file: {fileName}");
            xml.AppendLine($"  Source manifest: {aggregate}");
            xml.AppendLine("  The image does not carry this build time manifest as a separate file; it only carries the");
            xml.AppendLine("  merged manifest. The section(s) below were copied verbatim out of that merged manifest, so the");
            xml.AppendLine("  package entries, feature IDs and package groups are exactly the ones the product was built with.");
            xml.AppendLine($"  Sections copied: {string.Join(", ", sections.Select(x => x.Name.LocalName))}");
            xml.AppendLine("-->");
            xml.AppendLine("<FeatureManifest xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns=\"http://schemas.microsoft.com/embedded/2004/10/ImageUpdate\">");

            foreach (XElement section in sections)
            {
                foreach (string line in section.ToString().Replace("\r\n", "\n").Split('\n'))
                {
                    xml.AppendLine("  " + line.TrimEnd());
                }
            }

            xml.AppendLine("</FeatureManifest>");

            string directory = Path.Combine(outputFolder, "FeatureManifests", "Reconstructed");
            Directory.CreateDirectory(directory);

            outputPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(fileName) + ".from-aggregate.xml");
            File.WriteAllText(outputPath, xml.ToString(), Utf8NoBom);

            Logging.Log($"Reconstructed {fileName} from the aggregate manifest {aggregate} (sections: {string.Join(", ", sections.Select(x => x.Name.LocalName))}) -> {outputPath}", LoggingLevel.Warning);

            return true;
        }

        /// <summary>
        /// Provisioning / customization feature manifests select .ppkg files rather than servicing packages.
        /// Their content is not merged into the aggregate manifest, but the .ppkg files themselves are part of
        /// the image, so a clearly marked synthetic manifest is produced from the provisioning packages found
        /// in the export.
        /// </summary>
        private static bool TryWriteSyntheticProvisioningManifest(string outputFolder, string fileName, ExportResult result, out string outputPath)
        {
            outputPath = "";

            string baseName = Path.GetFileNameWithoutExtension(fileName);

            bool customization = baseName.Contains("Customization", StringComparison.OrdinalIgnoreCase);
            bool provisioning = baseName.Contains("Provisioning", StringComparison.OrdinalIgnoreCase);

            if (!customization && !provisioning)
            {
                return false;
            }

            List<PackageStat> packages = [.. result.Packages.Where(x => x.Type == "Provisioning")];
            List<PackageStat> selected = customization
                ? [.. packages.Where(x => x.Name.Contains("Customization", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("PPMSettings", StringComparison.OrdinalIgnoreCase))]
                : [.. packages.Where(x => !x.Name.Contains("Customization", StringComparison.OrdinalIgnoreCase) && !x.Name.Contains("PPMSettings", StringComparison.OrdinalIgnoreCase))];

            if (selected.Count == 0)
            {
                selected = packages;
            }

            if (selected.Count == 0)
            {
                return false;
            }

            string section = customization ? "CustomizationPackages" : "ProvisioningPackages";

            StringBuilder xml = new();

            xml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            xml.AppendLine("<!--");
            xml.AppendLine("  SYNTHETIC - NOT THE ORIGINAL MANIFEST.");
            xml.AppendLine($"  Requested file: {fileName}");
            xml.AppendLine("  The image does not carry this manifest, and its content is not merged into the aggregate manifest");
            xml.AppendLine("  either (it selects provisioning / customization packages, not servicing packages). The .ppkg files");
            xml.AppendLine("  it used to select are installed in the image, so they are listed below from what the image");
            xml.AppendLine("  actually contains. The element/attribute names follow the convention of the provisioned");
            xml.AppendLine("  .ppkg packages; verify before feeding this back into a build.");
            xml.AppendLine("-->");
            xml.AppendLine("<FeatureManifest xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns=\"http://schemas.microsoft.com/embedded/2004/10/ImageUpdate\">");
            xml.AppendLine($"  <{section}>");

            foreach (PackageStat package in selected)
            {
                string source = package.SourcePath;
                string imagePath = source.Contains(':') ? source[(source.IndexOf(':') + 1)..] : source;
                string folder = Path.GetDirectoryName(imagePath) ?? "";

                xml.AppendLine($"    <PackageFile Path=\"{XmlEscape(folder)}\" Name=\"{XmlEscape(package.Name)}.ppkg\" />");
            }

            xml.AppendLine($"  </{section}>");
            xml.AppendLine("</FeatureManifest>");

            string directory = Path.Combine(outputFolder, "FeatureManifests", "Reconstructed");
            Directory.CreateDirectory(directory);

            outputPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(fileName) + ".synthetic.xml");
            File.WriteAllText(outputPath, xml.ToString(), Utf8NoBom);

            Logging.Log($"Wrote SYNTHETIC feature manifest {fileName} listing {selected.Count} provisioning package(s) -> {outputPath}", LoggingLevel.Warning);

            return true;
        }

        /// <summary>
        /// Attributes installed packages to the OEM features of the OEMInput by matching the feature ID
        /// tokens against the package names (e.g. SURFACERT_DRIVERS -> pivotman319.SurfaceRT.*).
        /// </summary>
        private static List<(string Feature, string Package)> ComputeOemFeatureAttribution(ExportResult result)
        {
            List<(string Feature, string Package)> attributed = [];

            foreach (string feature in result.OemFeatures)
            {
                foreach (string token in feature.Split(['_', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.Length < 5 || GenericFeatureTokens.Contains(token, StringComparer.InvariantCultureIgnoreCase))
                    {
                        continue;
                    }

                    foreach (PackageStat package in result.Packages)
                    {
                        if (!package.Type.Equals("CBS", StringComparison.InvariantCultureIgnoreCase))
                        {
                            continue;
                        }

                        if (package.Name.IndexOf(token, StringComparison.InvariantCultureIgnoreCase) < 0)
                        {
                            continue;
                        }

                        if (!attributed.Contains((feature, package.Name)))
                        {
                            attributed.Add((feature, package.Name));
                        }
                    }
                }
            }

            return attributed;
        }

        /// <summary>
        /// Non-Microsoft packages of the image that no OEM feature could be attributed to. Such packages
        /// normally belong to a different BSP add-on kit manifest that is not present in the image either.
        /// </summary>
        private static List<string> GetUnattributedOemPackages(ExportResult result, List<(string Feature, string Package)> attributed)
        {
            HashSet<string> attributedPackages = new(attributed.Select(x => x.Package), StringComparer.OrdinalIgnoreCase);
            List<string> unattributed = [];

            foreach (PackageStat package in result.Packages)
            {
                if (!package.Type.Equals("CBS", StringComparison.InvariantCultureIgnoreCase)
                    && !package.Type.Equals("SPKG", StringComparison.InvariantCultureIgnoreCase))
                {
                    continue;
                }

                if (package.Name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (attributedPackages.Contains(package.Name))
                {
                    continue;
                }

                unattributed.Add(package.Name);
            }

            unattributed.Sort(StringComparer.OrdinalIgnoreCase);

            return unattributed;
        }

        /// <summary>
        /// Lists the non-Microsoft packages of the image that no OEM feature of the OEMInput could be
        /// attributed to. Such packages normally belong to a different BSP add-on kit manifest that is not
        /// part of this image (for example a board specific driver manifest), so they are reported here
        /// instead of being silently dropped when a missing feature manifest is reconstructed.
        /// </summary>
        private static void WriteUnattributedOemPackages(string outputFolder, ExportResult result)
        {
            if (result.Packages.Count == 0)
            {
                return;
            }

            List<string> names = GetUnattributedOemPackages(result, ComputeOemFeatureAttribution(result));

            if (names.Count == 0)
            {
                return;
            }

            Dictionary<string, PackageStat> byName = new(StringComparer.OrdinalIgnoreCase);

            foreach (PackageStat package in result.Packages)
            {
                byName.TryAdd(package.Name, package);
            }

            string directory = Path.Combine(outputFolder, "FeatureManifests");
            Directory.CreateDirectory(directory);

            StringBuilder tsv = new("Name\tArchitecture\tVersion\tPartition\tSourcePath\tNotes\n");

            foreach (string name in names)
            {
                result.UnattributedOemPackages.Add(name);

                if (!byName.TryGetValue(name, out PackageStat? package))
                {
                    continue;
                }

                tsv.Append(package.Name).Append('\t')
                   .Append(package.Architecture).Append('\t')
                   .Append(package.Version).Append('\t')
                   .Append(package.Partition).Append('\t')
                   .Append(package.SourcePath).Append('\t')
                   .Append("non-Microsoft package installed in the image, but no feature manifest present in the image declares it;")
                   .Append(" it most likely belongs to a BSP add-on kit manifest that is not part of this image")
                   .Append('\n');
            }

            File.WriteAllText(Path.Combine(directory, "unattributed_packages.tsv"), tsv.ToString(), Utf8NoBom);

            Logging.Log($"Package(s) without a feature manifest in the image: {names.Count} -> FeatureManifests\\unattributed_packages.tsv", LoggingLevel.Warning);
        }

        private static string BuildMissingFeatureManifestNote(string reference, string mirror, string fileName, string reconstructedPath, string status)
        {
            StringBuilder note = new();

            note.AppendLine($"Feature manifest referenced by OEMInput is not present in the image: {fileName}");
            note.AppendLine();
            note.AppendLine($"OEMInput <AdditionalFM> value : {reference}");
            note.AppendLine($"Canonical (mirrored) path     : {mirror}");
            note.AppendLine("Searched                      : Windows\\ImageUpdate\\FeatureManifest\\{Microsoft,OEM}\\<name>,");
            note.AppendLine("                                Windows\\Packages, Windows\\ImageUpdate and every partition,");
            note.AppendLine("                                recursively, case insensitive.");
            note.AppendLine();

            if (status == "reconstructed" && reconstructedPath.Length > 0)
            {
                note.AppendLine($"Reconstruction written to     : {reconstructedPath}");
                note.AppendLine("Reconstruction basis          : see the comment header at the top of the reconstruction file");
                note.AppendLine("                                (package attribution from the image, section split out of the");
                note.AppendLine("                                aggregate manifest, or a synthetic list of provisioning packages).");
                note.AppendLine("                                This is not the original build time manifest.");
            }
            else
            {
                note.AppendLine("Reconstruction               : not possible (no OEM feature could be attributed to installed packages).");
            }

            return note.ToString();
        }

        private static void WriteFeatureMap(IEnumerable<IDisk> disks, string outputFolder, ExportResult result)
        {
            if (result.MicrosoftFeatures.Count + result.OemFeatures.Count == 0)
            {
                return;
            }

            List<(string FileName, XDocument Document)> manifests = [];

            foreach (string vendor in FmVendors)
            {
                string directory = Path.Combine(outputFolder, "FeatureManifests", vendor);

                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (string file in Directory.GetFiles(directory, "*.xml"))
                {
                    try
                    {
                        manifests.Add((Path.GetFileName(file), XDocument.Load(file)));
                    }
                    catch
                    {
                        // A manifest that cannot be parsed simply does not contribute to the map.
                    }
                }
            }

            StringBuilder map = new("Feature\tSection\tSourceFM\tFeatureGroups\tPackageFiles\tPackagesInImage\tNotes\n");

            int resolved = 0;

            foreach ((string section, List<string> features) in new[] { ("Microsoft", result.MicrosoftFeatures), ("OEM", result.OemFeatures) })
            {
                foreach (string feature in features)
                {
                    List<string> sources = [];
                    List<string> groups = [];
                    List<string> packages = [];

                    foreach ((string fileName, XDocument document) in manifests)
                    {
                        foreach (XElement packageFile in document.Descendants().Where(x => x.Name.LocalName == "PackageFile"))
                        {
                            bool declares = packageFile.Descendants().Any(x => x.Name.LocalName == "FeatureID"
                                                                             && x.Value.Trim().Equals(feature, StringComparison.InvariantCultureIgnoreCase));

                            if (!declares)
                            {
                                continue;
                            }

                            if (!sources.Contains(fileName))
                            {
                                sources.Add(fileName);
                            }

                            string name = packageFile.Attribute("Name")?.Value ?? "";

                            if (name.Length > 0 && !packages.Contains(name))
                            {
                                packages.Add(name);
                            }
                        }

                        foreach (XElement group in document.Descendants().Where(x => x.Name.LocalName == "FeatureGroup"))
                        {
                            bool declares = group.Descendants().Any(x => x.Name.LocalName == "FeatureID"
                                                                      && x.Value.Trim().Equals(feature, StringComparison.InvariantCultureIgnoreCase));

                            if (!declares)
                            {
                                continue;
                            }

                            string key = fileName + ":" + (group.Attribute("Name")?.Value ?? "(unnamed)");

                            if (!groups.Contains(key))
                            {
                                groups.Add(key);
                            }
                        }
                    }

                    int present = 0;

                    foreach (string package in packages)
                    {
                        string packageName = package.EndsWith(".cab", StringComparison.InvariantCultureIgnoreCase) ? package[..^4] : package;

                        if (result.Packages.Any(x => x.Name.Equals(packageName, StringComparison.InvariantCultureIgnoreCase)))
                        {
                            present++;
                        }
                    }

                    bool isResolved = packages.Count > 0 || groups.Count > 0;

                    if (isResolved)
                    {
                        resolved++;
                    }

                    map.Append(feature).Append('\t')
                       .Append(section).Append('\t')
                       .Append(sources.Count == 0 ? "(none: not defined by any manifest present in the image)" : string.Join("; ", sources)).Append('\t')
                       .Append(string.Join("; ", groups)).Append('\t')
                       .Append(string.Join("; ", packages)).Append('\t')
                       .Append(packages.Count == 0 ? "-" : present + "/" + packages.Count).Append('\t')
                       .Append(isResolved ? "" : "feature id missing from every manifest in the image").Append('\n');
                }
            }

            result.OemInputFeaturesResolved = resolved;

            string root = Path.Combine(outputFolder, "FeatureManifests");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "feature_map.tsv"), map.ToString(), Utf8NoBom);

            Logging.Log($"Feature map: {resolved} / {result.OemInputFeatureCount} OEMInput feature(s) resolved to packages or feature groups.");
        }

        private static string XmlEscape(string value)
        {
            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static IEnumerable<(IPartition Partition, IFileSystem FileSystem)> Partitions(IEnumerable<IDisk> disks)
        {
            foreach (IDisk disk in disks)
            {
                foreach (IPartition partition in disk.Partitions)
                {
                    if (partition.FileSystem != null)
                    {
                        yield return (partition, partition.FileSystem);
                    }
                }
            }
        }

        private static void Walk(IFileSystem fileSystem, string path, StringBuilder files, PartitionStat stat, int depth)
        {
            if (depth > 64)
            {
                return;
            }

            string[] entries;
            string[] directories;

            try
            {
                entries = [.. fileSystem.GetFiles(path, "*", SearchOption.TopDirectoryOnly)];
                directories = [.. fileSystem.GetDirectories(path, "*", SearchOption.TopDirectoryOnly)];
            }
            catch
            {
                stat.Errors++;
                return;
            }

            foreach (string entry in entries)
            {
                try
                {
                    // Files flagged as reparse points / sparse files in OneCore compact images are
                    // WOF compressed payload files (not links) - they are readable and must be listed.
                    FileAttributes attributes = fileSystem.GetAttributes(entry);

                    long length = fileSystem.GetFileLength(entry);
                    DateTime lastWriteTime = fileSystem.GetLastWriteTime(entry);

                    files.Append(entry).Append('\t')
                         .Append(length).Append('\t')
                         .Append(lastWriteTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');

                    stat.FileCount++;
                    stat.TotalFileBytes += length;

                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.SparseFile)) != 0)
                    {
                        stat.WofFileCount++;
                    }
                }
                catch
                {
                    stat.Errors++;
                }
            }

            foreach (string directory in directories)
            {
                try
                {
                    FileAttributes attributes = fileSystem.GetAttributes(directory);

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch
                {
                    stat.Errors++;
                    continue;
                }

                Walk(fileSystem, directory, files, stat, depth + 1);
            }
        }

        private static void DumpPartition(IPartition partition, string imagePath)
        {
            Logging.Log($"Dumping raw partition {partition.Name} ({partition.Size} bytes) to {imagePath}...");

            // NOTE: the stream is owned by the partition (and may be shared with other partitions,
            // e.g. every WIM image partition shares one WIM stream) - never dispose it here.
            Stream source = partition.Stream;
            using FileStream destination = File.Create(imagePath);

            if (source.CanSeek)
            {
                source.Seek(0, SeekOrigin.Begin);
            }

            byte[] buffer = new byte[4 * 1024 * 1024];

            long total = 0;
            long nextReport = 0;

            int read;

            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                destination.Write(buffer, 0, read);
                total += read;

                if (total >= nextReport)
                {
                    Logging.Log($"  {total} / {partition.Size} bytes", returnLine: true);
                    nextReport += 256L * 1024 * 1024;
                }
            }

            Logging.Log($"Dumped {total} bytes for {partition.Name}.");
        }

        private static void AddRole(IFileSystem fileSystem, PartitionStat stat, string path, string role)
        {
            try
            {
                if (fileSystem.FileExists(path) || fileSystem.DirectoryExists(path))
                {
                    stat.Roles.Add(role);
                }
            }
            catch
            {
                // Role detection is best effort only.
            }
        }

        private static string DescribePartition(PartitionStat stat)
        {
            StringBuilder builder = new();

            builder.AppendLine($"Disk: {stat.Disk}");
            builder.AppendLine($"Name: {stat.Name}");
            builder.AppendLine($"ID: {stat.Id}");
            builder.AppendLine($"Type: {stat.Type}");
            builder.AppendLine($"Size: {stat.Size}");
            builder.AppendLine($"File system: {stat.FileSystem}");
            builder.AppendLine($"Files: {stat.FileCount}");
            builder.AppendLine($"Total file bytes: {stat.TotalFileBytes}");
            builder.AppendLine($"WOF/reparse-flagged payload files: {stat.WofFileCount}");
            builder.AppendLine($"Enumeration errors: {stat.Errors}");
            builder.AppendLine($"Raw image dumped: {stat.Dumped}");
            builder.AppendLine($"Roles: {string.Join(", ", stat.Roles)}");

            return builder.ToString();
        }

        private static string CleanName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "partition";
            }

            StringBuilder builder = new(name.Length);

            foreach (char c in name.Replace('\0', '-'))
            {
                builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            }

            return builder.ToString();
        }

        private static bool SafeFileExists(IFileSystem fileSystem, string path)
        {
            try
            {
                return fileSystem.FileExists(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool SafeDirExists(IFileSystem fileSystem, string path)
        {
            try
            {
                return fileSystem.DirectoryExists(path);
            }
            catch
            {
                return false;
            }
        }

        private static void CopyFileOut(IFileSystem fileSystem, string sourcePath, string destinationPath)
        {
            string? directory = Path.GetDirectoryName(destinationPath);

            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            FileAttributes attributes;
            DateTime lastWriteTime;

            try
            {
                attributes = fileSystem.GetAttributes(sourcePath) & ~FileAttributes.ReparsePoint;
                lastWriteTime = fileSystem.GetLastWriteTime(sourcePath);
            }
            catch
            {
                attributes = FileAttributes.Normal;
                lastWriteTime = DateTime.Now;
            }

            using (Stream source = fileSystem.OpenFile(sourcePath, FileMode.Open, FileAccess.Read))
            using (Stream destination = File.Create(destinationPath))
            {
                source.CopyTo(destination);
            }

            try
            {
                File.SetAttributes(destinationPath, attributes);
                File.SetLastWriteTime(destinationPath, lastWriteTime);
            }
            catch
            {
                // Timestamps are cosmetic only.
            }
        }

        private static string Sha256(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }
}
