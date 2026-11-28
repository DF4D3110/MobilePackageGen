using DiscUtils;
using System.Runtime.InteropServices;
using System.Xml.Serialization;

namespace MobilePackageGen
{
    public class CBSBuilder
    {
        /// <summary>
        /// Manifest compression switch for cabinet output.
        /// false (default): keep the DCM\x01 compressed manifests exactly as found on the source
        ///                  image - matches the original Microsoft packages that imageapp expects.
        /// true:            decompress manifests to plain XML before packaging (diagnostic fallback).
        /// </summary>
        public static bool UseUncompressedManifests { get; set; } = false;

        private static string GetCBSComponentName(XmlMum.Assembly cbs)
        {
            return $"{cbs.AssemblyIdentity.Name}~{cbs.AssemblyIdentity.PublicKeyToken}~{cbs.AssemblyIdentity.ProcessorArchitecture}~{(cbs.AssemblyIdentity.Language == "neutral" ? "" : cbs.AssemblyIdentity.Language)}~{cbs.AssemblyIdentity.Version}";
        }

        private static List<CabinetFileInfo> GetCabinetFileInfoForCbsPackage(XmlMum.Assembly cbs, IPartition partition, IEnumerable<IDisk> disks, out List<string> missingFiles)
        {
            List<CabinetFileInfo> fileMappings = [];
            missingFiles = [];

            IFileSystem fileSystem = partition.FileSystem!;

            bool SafeExists(string path) { try { return fileSystem.Exists(path); } catch { return false; } }
            bool SafeFileExists(string path) { try { return fileSystem.FileExists(path); } catch { return false; } }

            string WindowsServicingPackagesFolderPath = @"Windows\servicing\Packages";
            string WindowsSideBySideManifestsFolderPath = @"Windows\WinSxS\Manifests";

            string packageName = GetCBSComponentName(cbs);

            int i = 0;

            double oldPercentage = uint.MaxValue;

            if (cbs.Package.CustomInformation != null)
            {
                foreach (XmlMum.File packageFile in cbs.Package.CustomInformation.File)
                {
                    double percentage = (double)i++ * 50 / cbs.Package.CustomInformation.File.Count;

                    if (percentage != oldPercentage)
                    {
                        oldPercentage = percentage;
                        string progressBarString = Logging.GetDISMLikeProgressBar(percentage);

                        Logging.Log(progressBarString, returnLine: false);
                    }

                    // File names in cab files are all lower case
                    string fileName = packageFile.Name.ToLower();

                    // Prevent getting files from root of this program
                    if (fileName.StartsWith('\\'))
                    {
                        fileName = fileName[1..];
                    }

                    bool isManifest = false;

                    // If a manifest file is without any path, it must be retrieved from the manifest directory
                    if (!fileName.Contains('\\') && fileName.EndsWith(".manifest"))
                    {
                        isManifest = true;
                        fileName = Path.Combine(WindowsSideBySideManifestsFolderPath, fileName);
                    }

                    // We now replace macros with known values
                    string normalized = fileName.Replace("$(runtime.bootdrive)", "")
                                                        .Replace("$(runtime.systemroot)", "windows")
                                                        .Replace("$(runtime.fonts)", @"windows\fonts")
                                                        .Replace("$(runtime.inf)", @"windows\inf")
                                                        .Replace("$(runtime.system)", @"windows\system")
                                                        .Replace("$(runtime.system32)", @"windows\system32")
                                                        .Replace("$(runtime.wbem)", @"windows\system32\wbem")
                                                        .Replace("$(runtime.drivers)", @"windows\system32\drivers")
                                                        .Replace("$(runtime.programfiles)", "Program Files")
                                                        .Replace("$(runtime.programdata)", "ProgramData")
                                                        .Replace("$(runtime.startmenu)", @"ProgramData\Microsoft\Windows\Start Menu");

                    if (cbs.AssemblyIdentity.ProcessorArchitecture.Equals("arm64.arm"))
                    {
                        normalized = fileName.Replace("$(runtime.bootdrive)", "")
                                                        .Replace("$(runtime.systemroot)", "windows")
                                                        .Replace("$(runtime.fonts)", @"windows\fonts")
                                                        .Replace("$(runtime.inf)", @"windows\inf")
                                                        .Replace("$(runtime.system)", @"windows\system")
                                                        .Replace("$(runtime.system32)", @"windows\sysarm32")
                                                        .Replace("$(runtime.wbem)", @"windows\sysarm32\wbem")
                                                        .Replace("$(runtime.drivers)", @"windows\sysarm32\drivers")
                                                        .Replace("$(runtime.programfiles)", "Program Files (Arm)")
                                                        .Replace("$(runtime.programdata)", "ProgramData")
                                                        .Replace("$(runtime.startmenu)", @"ProgramData\Microsoft\Windows\Start Menu");
                    }

                    if (cbs.AssemblyIdentity.ProcessorArchitecture.Equals("arm64.x86"))
                    {
                        normalized = fileName.Replace("$(runtime.bootdrive)", "")
                                                        .Replace("$(runtime.systemroot)", "windows")
                                                        .Replace("$(runtime.fonts)", @"windows\fonts")
                                                        .Replace("$(runtime.inf)", @"windows\inf")
                                                        .Replace("$(runtime.system)", @"windows\system")
                                                        .Replace("$(runtime.system32)", @"windows\syswow64")
                                                        .Replace("$(runtime.wbem)", @"windows\syswow64\wbem")
                                                        .Replace("$(runtime.drivers)", @"windows\syswow64\drivers")
                                                        .Replace("$(runtime.programfiles)", "Program Files (x86)")
                                                        .Replace("$(runtime.programdata)", "ProgramData")
                                                        .Replace("$(runtime.startmenu)", @"ProgramData\Microsoft\Windows\Start Menu");
                    }

                    // Prevent getting files from root of this program
                    if (normalized.StartsWith('\\'))
                    {
                        normalized = normalized[1..];
                    }

                    // The package name is renamed to "update" in cab files, fix this
                    if (normalized.EndsWith("update.mum"))
                    {
                        normalized = normalized.Replace("update.mum", $"{packageName}.mum");

                        if (!normalized.Contains('\\'))
                        {
                            normalized = Path.Combine(WindowsServicingPackagesFolderPath, normalized);
                        }
                    }

                    // Same here for the catalog
                    if (normalized.EndsWith("update.cat"))
                    {
                        normalized = normalized.Replace("update.cat", $"{packageName}.cat");

                        if (!normalized.Contains('\\'))
                        {
                            normalized = Path.Combine(WindowsServicingPackagesFolderPath, normalized);
                        }
                    }

                    // For specific wow sub architecures, we want to fetch the files from the right place on the file system
                    string architecture = cbs.Package.Update?.Component?.AssemblyIdentity?.ProcessorArchitecture!;

                    if (normalized.StartsWith(@"windows\system32") && architecture?.Contains("arm64.arm") == true)
                    {
                        string newpath = normalized.Replace(@"windows\system32", @"windows\sysarm32");
                        if (SafeFileExists(newpath))
                        {
                            normalized = newpath;
                        }
                    }

                    // Prevent getting files from root of this program
                    if (normalized.StartsWith('\\'))
                    {
                        normalized = normalized[1..];
                    }

                    if (!SafeExists(normalized) && normalized.EndsWith(".manifest"))
                    {
                        normalized = Path.Combine(WindowsSideBySideManifestsFolderPath, normalized.Split('\\')[^1]);
                    }

                    if (!SafeExists(normalized) && architecture?.Contains("arm64.arm") == true && SafeExists(normalized.Replace(@"windows\sysarm32", @"windows\system32")))
                    {
                        normalized = normalized.Replace(@"windows\sysarm32", @"windows\system32");
                    }

                    CabinetFileInfo? cabinetFileInfo = null;

                    // If we end in bin, and the package is marked binary partition, this is a partition on one of the device disks, retrieve it
                    if (normalized.EndsWith(".bin") && cbs.Package.BinaryPartition.Equals("true", StringComparison.CurrentCultureIgnoreCase))
                    {
                        foreach (IDisk disk in disks)
                        {
                            bool done = false;

                            foreach (IPartition diskPartition in disk.Partitions)
                            {
                                if (diskPartition.Name.Split("\0")[0].Equals(cbs.Package.TargetPartition, StringComparison.InvariantCultureIgnoreCase))
                                {
                                    done = true;

                                    diskPartition.Stream.Seek(0, SeekOrigin.Begin);

                                    long declaredSize = 0;
                                    try { declaredSize = long.Parse(packageFile.Size); } catch { }
                                    long actualSize = declaredSize;
                                    try
                                    {
                                        if (diskPartition.Stream.CanSeek && diskPartition.Stream.Length > 0)
                                        {
                                            actualSize = Math.Min(declaredSize, diskPartition.Stream.Length);
                                        }
                                    }
                                    catch { }

                                    cabinetFileInfo = new CabinetFileInfo()
                                    {
                                        FileName = packageFile.Cabpath,
                                        FileStream = new Substream(diskPartition.Stream, actualSize),
                                        Attributes = FileAttributes.Normal,
                                        DateTime = DateTime.Now
                                    };
                                    break;
                                }
                            }

                            if (done)
                            {
                                break;
                            }
                        }
                    }
                    else
                    {
                        if (!SafeFileExists(normalized))
                        {
                            string[] partitionNamesWithLinks = ["data", "efiesp", "osdata", "dpp", "mmos"];

                            foreach (string partitionNameWithLink in partitionNamesWithLinks)
                            {
                                if (normalized.StartsWith($"{partitionNameWithLink}\\", StringComparison.InvariantCultureIgnoreCase))
                                {
                                    foreach (IDisk disk in disks)
                                    {
                                        bool done = false;

                                        foreach (IPartition diskPartition in disk.Partitions)
                                        {
                                            if (diskPartition.Name.Split("\0")[0].Equals(partitionNameWithLink, StringComparison.InvariantCultureIgnoreCase))
                                            {
                                                done = true;

                                                IFileSystem? fileSystemData = diskPartition.FileSystem;

                                                if (fileSystemData == null)
                                                {
                                                    break;
                                                }

                                                string targetFile = normalized[(partitionNameWithLink.Length + 1)..];

                                                if (!fileSystemData.FileExists(targetFile))
                                                {
                                                    break;
                                                }

                                                cabinetFileInfo = new CabinetFileInfo()
                                                {
                                                    FileName = packageFile.Cabpath,
                                                    FileStream = fileSystemData.OpenFile(targetFile, FileMode.Open, FileAccess.Read),
                                                    Attributes = fileSystemData.GetAttributes(targetFile) & ~FileAttributes.ReparsePoint,
                                                    DateTime = fileSystemData.GetLastWriteTime(targetFile)
                                                };

                                                break;
                                            }
                                        }

                                        if (done)
                                        {
                                            break;
                                        }
                                    }

                                    break;
                                }
                            }

                            // Generic cross-partition fallback: when the primary
                            // partition does not contain the file, strip known
                            // partition-link prefixes (data\, efiesp\, osdata\, ...)
                            // and search every partition's file system. This handles
                            // superfloppy VHDs whose partition name is "Partition1"
                            // instead of the link name (e.g. the 17705 Talkman disk
                            // set), where manifest paths such as
                            // "data\test\bin\frtool.exe" would otherwise never match.
                            if (cabinetFileInfo == null)
                            {
                                foreach (IDisk fallbackDisk in disks)
                                {
                                    bool doneFallback = false;

                                    foreach (IPartition fallbackPartition in fallbackDisk.Partitions)
                                    {
                                        IFileSystem? fallbackFileSystem = fallbackPartition.FileSystem;

                                        if (fallbackFileSystem == null)
                                        {
                                            continue;
                                        }

                                        string candidate = normalized;

                                        foreach (string partitionNameWithLink in partitionNamesWithLinks)
                                        {
                                            if (candidate.StartsWith($"{partitionNameWithLink}\\", StringComparison.InvariantCultureIgnoreCase))
                                            {
                                                candidate = candidate[(partitionNameWithLink.Length + 1)..];
                                                break;
                                            }
                                        }

                                        try
                                        {
                                            if (!fallbackFileSystem.FileExists(candidate))
                                            {
                                                continue;
                                            }

                                            cabinetFileInfo = new CabinetFileInfo()
                                            {
                                                FileName = packageFile.Cabpath,
                                                FileStream = fallbackFileSystem.OpenFile(candidate, FileMode.Open, FileAccess.Read),
                                                Attributes = fallbackFileSystem.GetAttributes(candidate) & ~FileAttributes.ReparsePoint,
                                                DateTime = fallbackFileSystem.GetLastWriteTime(candidate)
                                            };

                                            doneFallback = true;
                                            break;
                                        }
                                        catch
                                        {
                                            // Try the next partition.
                                        }
                                    }

                                    if (doneFallback)
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            try
                            {
                                Stream fileStream = fileSystem.OpenFile(normalized, FileMode.Open, FileAccess.Read);
                                if (isManifest && UseUncompressedManifests)
                                {
                                    if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                                    {
                                        throw new NotImplementedException("The compression algorithm this data block uses is not currently implemented.");
                                    }

                                    fileStream = LibSxS.Delta.DeltaAPI.LoadManifest(fileStream);
                                }

                                FileAttributes attrs = FileAttributes.Normal;
                                DateTime dt = DateTime.Now;
                                try { attrs = fileSystem.GetAttributes(normalized) & ~FileAttributes.ReparsePoint; } catch { }
                                try { dt = fileSystem.GetLastWriteTime(normalized); } catch { }

                                cabinetFileInfo = new CabinetFileInfo()
                                {
                                    FileName = packageFile.Cabpath,
                                    FileStream = fileStream,
                                    Attributes = attrs,
                                    DateTime = dt
                                };
                            }
                            catch
                            {
                                cabinetFileInfo = null;
                            }
                        }
                    }

                    if (cabinetFileInfo != null)
                    {
                        fileMappings.Add(cabinetFileInfo);
                    }
                    else
                    {
                        Logging.Log($"\rWarning: File not found (skipped): {normalized}\n", LoggingLevel.Warning);
                        missingFiles.Add(normalized);
                    }
                }
            }

            return fileMappings;
        }

        /// <summary>
        /// If the package manifest references a catalog (.cat) that was not found among the mapped
        /// files, build one inline: dump the mapped files to a temp dir, hash them via the WPMT CDF
        /// builder, produce the catalog with makecat and sign it with the TestCatSigner certificate.
        /// The hashes are computed over the exact bytes that go into the cabinet, so imageapp hash
        /// validation matches by construction.
        /// </summary>
        private static IEnumerable<CabinetFileInfo> EnsureCatalog(XmlMum.Assembly cbs, IEnumerable<CabinetFileInfo> fileMappings)
        {
            // 1. Does the manifest reference a catalog?
            string? catalogCabpath = null;

            if (cbs.Package.CustomInformation?.File != null)
            {
                foreach (XmlMum.File packageFile in cbs.Package.CustomInformation.File)
                {
                    if (packageFile.Name.EndsWith(".cat", StringComparison.InvariantCultureIgnoreCase))
                    {
                        catalogCabpath = string.IsNullOrEmpty(packageFile.Cabpath) ? packageFile.Name : packageFile.Cabpath;
                        break;
                    }
                }
            }

            if (catalogCabpath == null)
            {
                return fileMappings;
            }

            // 2. Already mapped (source had a catalog)?
            if (fileMappings.Any(x => x.FileName.Equals(catalogCabpath, StringComparison.InvariantCultureIgnoreCase)))
            {
                return fileMappings;
            }

            // 3. Build inline.
            Logging.Log($"Catalog not found on source - building inline: {catalogCabpath}");

            string tempRoot = Path.Combine(Path.GetTempPath(), "MobilePackageGen_Cat", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            try
            {
                List<CatalogFileEntry> entries = [];

                foreach (CabinetFileInfo mapping in fileMappings)
                {
                    string relPath = mapping.FileName.Replace('\\', Path.DirectorySeparatorChar);
                    string destPath = Path.Combine(tempRoot, relPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                    using (FileStream outFile = File.Create(destPath))
                    {
                        mapping.FileStream.Seek(0, SeekOrigin.Begin);
                        mapping.FileStream.CopyTo(outFile);
                    }

                    entries.Add(new CatalogFileEntry(mapping.FileName, destPath));
                }

                string catalogName = Path.GetFileName(catalogCabpath);
                string cdfPath = Path.Combine(tempRoot, "package.cdf");

                CatBuilder.BuildCatalog(cdfPath, catalogName, tempRoot, entries);

                string catPath = Path.Combine(tempRoot, catalogName);

                if (!File.Exists(catPath))
                {
                    Logging.Log($"  Inline catalog build failed: {catPath} not produced", LoggingLevel.Warning);
                    return fileMappings;
                }

                // Copy the catalog into memory so the temp dir can be removed immediately.
                MemoryStream catStream = new();
                using (FileStream fs = File.OpenRead(catPath))
                {
                    fs.CopyTo(catStream);
                }
                catStream.Seek(0, SeekOrigin.Begin);

                List<CabinetFileInfo> newMappings = [.. fileMappings];
                newMappings.Add(new CabinetFileInfo
                {
                    FileName = catalogCabpath,
                    FileStream = catStream,
                    Attributes = FileAttributes.Normal,
                    DateTime = DateTime.Now
                });

                Logging.Log($"  Inline catalog added: {catalogCabpath} ({catStream.Length} bytes)");

                return newMappings;
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        public static void BuildCBS(IEnumerable<IDisk> disks, string destination_path, UpdateHistory.UpdateHistory? updateHistory)
        {
            BuildCBS(disks, destination_path, updateHistory, null);
        }

        public static void BuildCBS(IEnumerable<IDisk> disks, string destination_path, UpdateHistory.UpdateHistory? updateHistory, HashSet<string>? selectedPackages)
        {
            Logging.Log();
            Logging.Log("Building CBS Cabinet Files...");
            Logging.Log();

            BuildCabinets(disks, destination_path, updateHistory, selectedPackages);

            Logging.Log();
            Logging.Log("Cleaning up...");
            Logging.Log();

            TempManager.CleanupTempFiles();
        }

        private static List<IPartition> GetPartitionsWithServicing(IEnumerable<IDisk> disks)
        {
            List<IPartition> fileSystemsWithServicing = [];

            foreach (IDisk disk in disks)
            {
                foreach (IPartition partition in disk.Partitions)
                {
                    IFileSystem? fileSystem = partition.FileSystem;

                    if (fileSystem != null)
                    {
                        try
                        {
                            if (fileSystem.DirectoryExists(@"Windows\Servicing\Packages"))
                            {
                                fileSystemsWithServicing.Add(partition);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logging.Log($"Error: Looking up file system servicing failed! {ex.Message}", LoggingLevel.Error);
                        }
                    }
                }
            }

            return fileSystemsWithServicing;
        }

        private static int GetPackageCount(IEnumerable<IDisk> disks)
        {
            int count = 0;

            IEnumerable<IPartition> partitionsWithCbsServicing = GetPartitionsWithServicing(disks);

            foreach (IPartition partition in partitionsWithCbsServicing)
            {
                IFileSystem fileSystem = partition.FileSystem!;

                IEnumerable<string> manifestFiles = fileSystem.GetFilesWithNtfsIssueWorkaround(@"Windows\servicing\Packages", "*.mum", SearchOption.TopDirectoryOnly);

                count += manifestFiles.Count();
            }

            return count;
        }

        private static void BuildCabinets(IEnumerable<IDisk> disks, string outputPath, UpdateHistory.UpdateHistory? updateHistory, HashSet<string>? selectedPackages = null)
        {
            int packagesCount = GetPackageCount(disks);
            List<(string cabFile, string error)> buildErrors = new();

            IEnumerable<IPartition> partitionsWithCbsServicing = GetPartitionsWithServicing(disks);

            int i = 0;

            foreach (IPartition partition in partitionsWithCbsServicing)
            {
                IFileSystem fileSystem = partition.FileSystem!;

                IEnumerable<string> manifestFiles = fileSystem.GetFilesWithNtfsIssueWorkaround(@"Windows\servicing\Packages", "*.mum", SearchOption.TopDirectoryOnly);

                foreach (string manifestFile in manifestFiles)
                {
                    string cabFileName = "";
                    string cabFile = "";
                    try
                    {
                        Stream stream = fileSystem.OpenFile(manifestFile, FileMode.Open, FileAccess.Read);
                        XmlSerializer serializer = new(typeof(XmlMum.Assembly));
                        XmlMum.Assembly cbs = (XmlMum.Assembly)serializer.Deserialize(stream)!;

                        (cabFileName, cabFile) = BuildMetadataHandler.GetPackageNamingForCBS(cbs, updateHistory);

                        if (string.IsNullOrEmpty(cabFileName) && string.IsNullOrEmpty(cabFile))
                        {
                            string packageName = $"{cbs.AssemblyIdentity.Name.Replace($"_{cbs.AssemblyIdentity.Language}", "", StringComparison.InvariantCultureIgnoreCase)}";

                            if (!packageName.Contains("InboxCompDB"))
                            {
                                packageName = $"{packageName}~{cbs.AssemblyIdentity.PublicKeyToken.Replace("628844477771337a", "31bf3856ad364e35", StringComparison.InvariantCultureIgnoreCase)}~{cbs.AssemblyIdentity.ProcessorArchitecture}~{(cbs.AssemblyIdentity.Language == "neutral" ? "" : cbs.AssemblyIdentity.Language)}~";
                            }

                            string partitionName = partition.Name.Replace("\0", "-");

                            if (!string.IsNullOrEmpty(cbs.Package.TargetPartition))
                            {
                                partitionName = cbs.Package.TargetPartition;
                            }

                            cabFileName = Path.Combine(partitionName, packageName);

                            cabFile = Path.Combine(outputPath, $"{cabFileName}.cab");
                        }
                        else
                        {
                            cabFile = Path.Combine(outputPath, cabFile);
                        }

                        if (selectedPackages != null && !selectedPackages.Contains(Path.GetFileName(cabFileName)))
                        {
                            i++;
                            continue;
                        }

                        string componentStatus = $"Creating package {i + 1} of {packagesCount} - {Path.GetFileName(cabFileName)}";
                        if (Logging.HasConsole && componentStatus.Length > Console.BufferWidth - 24 - 1)
                        {
                            componentStatus = $"{componentStatus[..(Console.BufferWidth - 24 - 4)]}...";
                        }

                        Logging.Log(componentStatus);
                        string progressBarString = Logging.GetDISMLikeProgressBar(0);
                        Logging.Log(progressBarString, returnLine: false);

                        string fileStatus = "";

                        if (!File.Exists(cabFile))
                        {
                            List<string> missingFiles;
                            List<CabinetFileInfo> fileMappings = [.. GetCabinetFileInfoForCbsPackage(cbs, partition, disks, out missingFiles)];

                            // Per-package validation log: every package is reported, missing files are listed.
                            Logging.Log($"Validation: {Path.GetFileName(cabFileName)} - declared {cbs.Package.CustomInformation?.File.Count ?? 0} file(s), mapped {fileMappings.Count} file(s), missing {missingFiles.Count} file(s)");

                            foreach (string missingFile in missingFiles)
                            {
                                Logging.Log($"  Missing: {missingFile}", LoggingLevel.Warning);
                            }

                            // Inline catalog generation: if the package manifest references a catalog
                            // but no catalog file was found on the source, build one from the mapped
                            // files (hash -> CDF -> makecat -> signtool). Hashes come from the exact
                            // bytes that go into the cabinet, so imageapp hash validation cannot drift.
                            if (missingFiles.Count == 0)
                            {
                                fileMappings = [.. EnsureCatalog(cbs, fileMappings)];
                            }

                            if (cabFile.EndsWith(".spkg", StringComparison.OrdinalIgnoreCase))
                            {
                                // The image this was reconstructed from carries no Windows\Packages\DsmFiles, so the
                                // original DSM is gone and the package would only hold the flat payload. Rebuild a
                                // self describing DSM from the CBS manifest and drop the CBS only update.mum/update.cat
                                // members so the result looks like the .spkg the build produced.
                                fileMappings.RemoveAll(x => x.FileName.Equals("update.mum", StringComparison.OrdinalIgnoreCase) || x.FileName.Equals("update.cat", StringComparison.OrdinalIgnoreCase));

                                if (!fileMappings.Any(x => x.FileName.EndsWith(".dsm.xml", StringComparison.OrdinalIgnoreCase)))
                                {
                                    fileMappings.Add(SPKGBuilder.BuildReconstructedDsm(cbs, fileMappings));
                                }
                            }

                            // Cab Creation is only supported on Windows
                            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                            {
                                if (fileMappings.Any())
                                {
                                    if (Path.GetDirectoryName(cabFile) is string directory && !Directory.Exists(directory))
                                    {
                                        Directory.CreateDirectory(directory);
                                    }

                                    if (ContainerOSWrapperBuilder.IsWrapperPackage(cbs))
                                    {
                                        // This is a Wrapper package that needs to be contained in a wim.
                                        // First index of a wim wraper package contains said cbs component
                                        // (same content as the cab we would have generated normally
                                        // Second index contains the whole content of the directory in
                                        // the windows installation at the "ApplyTo" location
                                        // Note: The ApplyTo path is relative to WINDIR (ApplyTo can be equal to
                                        // "\Containers\Vail\BaseLayer" and the directory is in "C:\Windows\Containers\Vail\BaseLayer"

                                        // Still build the cab for now
                                        CabinetBuilder.BuildCab(cabFile, fileMappings, ref fileStatus);

                                        ContainerOSWrapperBuilder.BuildWrapper(cabFile, fileMappings, ref fileStatus, partition, cbs.Package.ApplyTo);
                                    }
                                    else
                                    {
                                        CabinetBuilder.BuildCab(cabFile, fileMappings, ref fileStatus);
                                    }
                                }
                            }

                            foreach (CabinetFileInfo fileMapping in fileMappings)
                            {
                                fileMapping.FileStream.Close();
                            }
                        }
                        else
                        {
                            Logging.Log($"CAB already exists! Skipping. {cabFile}", LoggingLevel.Warning);
                        }

                        if (i != packagesCount - 1)
                        {
                            if (Logging.HasConsole)
                                Console.SetCursorPosition(0, Console.CursorTop - 1);

                            Logging.Log(new string(' ', componentStatus.Length));
                            Logging.Log(Logging.GetDISMLikeProgressBar(100));

                            if (string.IsNullOrEmpty(fileStatus))
                            {
                                Logging.Log(new string(' ', fileStatus.Length));
                                Logging.Log(new string(' ', 60));
                            }
                            else
                            {
                                Logging.Log(new string(' ', fileStatus.Length));
                                Logging.Log(Logging.GetDISMLikeProgressBar(100));
                            }

                            if (Logging.HasConsole)
                                Console.SetCursorPosition(0, Console.CursorTop - 4);
                        }
                        else
                        {
                            Logging.Log($"\r{Logging.GetDISMLikeProgressBar(100)}");

                            if (string.IsNullOrEmpty(fileStatus))
                            {
                                Logging.Log();
                                Logging.Log(new string(' ', 60));
                            }
                            else
                            {
                                Logging.Log();
                                Logging.Log(Logging.GetDISMLikeProgressBar(100));
                            }
                        }

                        i++;
                    }
                    catch (Exception ex)
                    {
                        Logging.Log($"Error: CAB creation failed! {ex.Message}", LoggingLevel.Error);
                        Logging.Log($"Stack Trace: {ex.StackTrace}", LoggingLevel.Error);
                        buildErrors.Add((cabFile, ex.Message));

                        try
                        {
                            if (!string.IsNullOrEmpty(cabFile) && !File.Exists(cabFile))
                            {
                                string? dir = Path.GetDirectoryName(cabFile);
                                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                                {
                                    Directory.CreateDirectory(dir);
                                }
                                string status = "";
                                CabinetBuilder.BuildCab(cabFile, Array.Empty<CabinetFileInfo>(), ref status);
                            }
                        }
                        catch { }
                    }
                }
            }

            if (buildErrors.Count > 0)
            {
                Logging.Log();
                Logging.Log("=== CAB Build Errors Summary ===", LoggingLevel.Error);
                foreach (var (file, error) in buildErrors)
                {
                    Logging.Log($"  FAILED: {file}", LoggingLevel.Error);
                    Logging.Log($"    Error: {error}", LoggingLevel.Error);
                }
                Logging.Log($"Total: {buildErrors.Count} failed package(s)", LoggingLevel.Error);
                Logging.Log("=================================", LoggingLevel.Error);
            }
        }
    }
}
