using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Xml.Linq;
using GHIElectronics.TinyCLR.VisualStudio.ProjectSystem;

namespace TinyFlash
{
    /// <summary>Restores, builds and converts a TinyCLR project into deployable .pe images (same pipeline as TinyCLR Config's build-tca).</summary>
    internal static class ProjectBuilder
    {
        public static void Restore(string projectPath, bool force = false)
        {
            string projectDir = Path.GetDirectoryName(projectPath);
            string packagesConfig = Path.Combine(projectDir, "packages.config");
            if (!File.Exists(packagesConfig))
                return; // PackageReference projects are restored by MSBuild /restore

            string packagesDir = FindPackagesDir(projectPath);
            var packages = XDocument.Load(packagesConfig).Root.Elements("package")
                .Select(p => (Id: (string)p.Attribute("id"), Version: (string)p.Attribute("version")))
                .ToList();

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using var http = new HttpClient();

            foreach (var (id, version) in packages)
            {
                string target = Path.Combine(packagesDir, id + "." + version);
                string nupkgPath = Path.Combine(target, id + "." + version + ".nupkg");
                if (!force && File.Exists(nupkgPath))
                    continue;

                Log.Info($"Restoring {id} {version}");
                DownloadPackage(http, id, version, target);
            }
        }

        private static void DownloadPackage(HttpClient http, string id, string version, string target)
        {
            string lower = id.ToLowerInvariant(), lowerVersion = version.ToLowerInvariant();
            string url = $"https://api.nuget.org/v3-flatcontainer/{lower}/{lowerVersion}/{lower}.{lowerVersion}.nupkg";
            byte[] data = http.GetByteArrayAsync(url).GetAwaiter().GetResult();

            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(target);

            using (var zip = new ZipArchive(new MemoryStream(data)))
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith("/") || entry.FullName.StartsWith("_rels/") ||
                        entry.FullName.StartsWith("package/") || entry.FullName == "[Content_Types].xml")
                        continue;

                    string destination = Path.GetFullPath(Path.Combine(target, Uri.UnescapeDataString(entry.FullName)));
                    if (!destination.StartsWith(Path.GetFullPath(target) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Package {id} contains an invalid path: {entry.FullName}");

                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            File.WriteAllBytes(Path.Combine(target, id + "." + version + ".nupkg"), data);
        }

        /// <summary>
        /// The .NET SDK's MSBuild insists on .NET Framework reference assemblies for a classic net48 project (MSB3644),
        /// even though TinyCLR builds with NoStdLib. Point it at the reference-assembly package instead of a Developer Pack.
        /// </summary>
        private static string FindNetFrameworkRoot()
        {
            const string id = "Microsoft.NETFramework.ReferenceAssemblies.net48", version = "1.0.3";

            string nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            string cached = Path.Combine(nugetRoot, id.ToLowerInvariant());
            if (Directory.Exists(cached))
            {
                string build = Directory.GetDirectories(cached)
                    .Select(d => Path.Combine(d, "build"))
                    .FirstOrDefault(d => Directory.Exists(Path.Combine(d, ".NETFramework", "v4.8")));
                if (build != null)
                    return build;
            }

            string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TinyFlash", id + "." + version);
            if (!Directory.Exists(Path.Combine(local, "build", ".NETFramework", "v4.8")))
            {
                Log.Info($"Downloading {id} {version}");
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using var http = new HttpClient();
                DownloadPackage(http, id, version, local);
            }

            return Path.Combine(local, "build");
        }

        /// <summary>Builds the project and returns the deployment list: ("o"|"s") + assembly name -> 4-byte aligned .pe image.</summary>
        public static List<KeyValuePair<string, byte[]>> Build(string projectPath, string configuration)
        {
            Restore(projectPath);

            Log.Step($"Building {Path.GetFileName(projectPath)} ({configuration})");
            var (msbuild, prefix) = FindMsBuild();
            string extra = msbuild == "dotnet" ? $" \"/p:TargetFrameworkRootPath={FindNetFrameworkRoot()}\"" : "";
            int exit = Run(msbuild, $"{prefix}\"{projectPath}\" /t:Build /p:Configuration={configuration} /nologo /v:minimal{extra}",
                Path.GetDirectoryName(projectPath));
            if (exit != 0)
                throw new ToolException("MSBuild failed.");

            string entry = FindEntryAssembly(projectPath, configuration)
                ?? throw new ToolException("Could not locate the build output assembly.");

            Log.Step("Generating .pe files");
            var hintPaths = ReadAllHintPaths(projectPath);
            var searchFolders = new List<string> { Path.GetDirectoryName(entry) };
            foreach (string hint in hintPaths.Values)
            {
                string folder = Path.GetDirectoryName(hint);
                if (!string.IsNullOrEmpty(folder) && !searchFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                    searchFolders.Add(folder);
            }

            Version corlibVersion = null;
            string corlib = searchFolders.Select(f => Path.Combine(f, "mscorlib.dll")).FirstOrDefault(File.Exists);
            if (corlib != null)
                corlibVersion = AssemblyName.GetAssemblyName(corlib).Version;

            var dependencies = new DependencyResolver(hintPaths, searchFolders, corlibVersion).Resolve(entry, useAppDomain: true);
            if (!dependencies.Success)
                throw new ToolException("Dependency resolution failed:\n" + string.Join("\n", dependencies.Errors));

            string peDir = Path.Combine(Path.GetDirectoryName(entry), "pe");
            var output = dependencies.GenerateOutput(generateBigEndian: false, peDir);
            foreach (string line in output)
                Log.Detail(line);
            if (output.Any(l => l.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new ToolException("MetadataProcessor failed.");

            var images = new List<KeyValuePair<string, byte[]>>();
            foreach (Dependency dependency in dependencies.Dependencies)
            {
                string pe = Path.Combine(peDir, dependency.Name.Name + ".pe");
                if (!File.Exists(pe))
                    throw new ToolException($"Missing {pe}.");

                byte[] raw = File.ReadAllBytes(pe);
                byte[] aligned = new byte[(raw.Length + 3) / 4 * 4];
                Array.Copy(raw, aligned, raw.Length);
                images.Add(new KeyValuePair<string, byte[]>((IsSecured(dependency) ? "s" : "o") + dependency.Name.Name, aligned));
                Log.Detail($"{dependency.Name.Name,-50} {aligned.Length,8:N0} bytes");
            }

            Log.Info($"{images.Count} assemblies, {images.Sum(i => i.Value.Length):N0} bytes total");
            return images;
        }

        /// <summary>Finds the TinyCLR project: the given path, or the single TinyCLR .csproj under the current folder.</summary>
        public static string FindProject(string pathOrNull)
        {
            if (!string.IsNullOrEmpty(pathOrNull))
            {
                string full = Path.GetFullPath(pathOrNull);
                if (File.Exists(full))
                    return full;
                if (Directory.Exists(full))
                    return FindProjectIn(full);
                throw new ToolException($"Project '{pathOrNull}' not found.");
            }

            return FindProjectIn(Environment.CurrentDirectory);
        }

        private static string FindProjectIn(string folder)
        {
            var candidates = Directory.EnumerateFiles(folder, "*.csproj", SearchOption.AllDirectories)
                .Where(p => p.IndexOf(@"\bin\", StringComparison.OrdinalIgnoreCase) < 0 &&
                            p.IndexOf(@"\obj\", StringComparison.OrdinalIgnoreCase) < 0 &&
                            File.ReadAllText(p).IndexOf("GHIElectronics.TinyCLR.", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            !Path.GetFileName(p).Equals("TinyFlash.csproj", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 1)
                return candidates[0];
            if (candidates.Count == 0)
                throw new ToolException($"No TinyCLR project found under '{folder}'.");
            throw new ToolException("Several TinyCLR projects found, pass one explicitly:\n  " + string.Join("\n  ", candidates));
        }

        private static bool IsSecured(Dependency dependency)
        {
            if (dependency.Name.Name == "mscorlib")
                return false;

            // A secured assembly is marked with [assembly: AssemblyConfiguration("secure")]. Read the attribute
            // from metadata only: the assembly targets the TinyCLR corlib and cannot be loaded for execution.
            try
            {
                var assembly = Assembly.ReflectionOnlyLoadFrom(dependency.Path);
                return assembly.GetCustomAttributesData().Any(a =>
                    a.AttributeType.FullName == typeof(AssemblyConfigurationAttribute).FullName &&
                    a.ConstructorArguments.Any(arg => string.Equals(arg.Value?.ToString(), "secure", StringComparison.OrdinalIgnoreCase)));
            }
            catch
            {
                return false;
            }
        }

        private static string FindPackagesDir(string projectPath)
        {
            string projectDir = Path.GetDirectoryName(projectPath);
            var ns = XDocument.Load(projectPath).Root.Name.Namespace;
            foreach (var hint in XDocument.Load(projectPath).Descendants(ns + "HintPath"))
            {
                string value = hint.Value;
                int index = value.IndexOf(@"packages\", StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                    return Path.GetFullPath(Path.Combine(projectDir, value.Substring(0, index + "packages".Length)));
            }

            return Path.GetFullPath(Path.Combine(projectDir, "..", "packages"));
        }

        private static (string exe, string prefix) FindMsBuild()
        {
            string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (File.Exists(vswhere))
            {
                string found = Capture(vswhere, "-latest -prerelease -products * -requires Microsoft.Component.MSBuild -find MSBuild\\**\\Bin\\MSBuild.exe")
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(found) && File.Exists(found))
                    return (found, "");
            }

            // No Visual Studio: the .NET SDK's MSBuild can build the classic project as well.
            return ("dotnet", "msbuild ");
        }

        private static string FindEntryAssembly(string projectPath, string configuration)
        {
            var doc = XDocument.Load(projectPath);
            var ns = doc.Root.Name.Namespace;
            string name = doc.Descendants(ns + "AssemblyName").FirstOrDefault()?.Value.Trim() ?? Path.GetFileNameWithoutExtension(projectPath);
            string type = doc.Descendants(ns + "OutputType").FirstOrDefault()?.Value.Trim() ?? "Library";
            string extension = type.Equals("Exe", StringComparison.OrdinalIgnoreCase) || type.Equals("WinExe", StringComparison.OrdinalIgnoreCase) ? ".exe" : ".dll";

            string path = Path.Combine(Path.GetDirectoryName(projectPath), "bin", configuration, name + extension);
            return File.Exists(path) ? path : null;
        }

        /// <summary>Reference name -> HintPath, following imported .props/.targets (same as TinyCLR Config).</summary>
        private static Dictionary<string, string> ReadAllHintPaths(string projectPath)
        {
            var hintPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ReadHintPaths(Path.GetFullPath(projectPath), hintPaths, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return hintPaths;
        }

        private static void ReadHintPaths(string file, Dictionary<string, string> hintPaths, HashSet<string> visited)
        {
            if (!File.Exists(file) || !visited.Add(file))
                return;

            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch { return; }

            var ns = doc.Root.Name.Namespace;
            string dir = Path.GetDirectoryName(file);

            foreach (var reference in doc.Descendants(ns + "Reference"))
            {
                string include = reference.Attribute("Include")?.Value;
                string hint = reference.Element(ns + "HintPath")?.Value;
                if (string.IsNullOrWhiteSpace(include) || string.IsNullOrWhiteSpace(hint))
                    continue;

                string key = include.Split(',')[0].Trim();
                if (!hintPaths.ContainsKey(key))
                    hintPaths[key] = ResolvePath(hint, dir);
            }

            foreach (var import in doc.Descendants(ns + "Import"))
            {
                string project = import.Attribute("Project")?.Value;
                if (!string.IsNullOrWhiteSpace(project) && !project.Contains("$(MSBuild"))
                    ReadHintPaths(ResolvePath(project, dir), hintPaths, visited);
            }
        }

        private static string ResolvePath(string raw, string dir)
        {
            string path = raw.Replace("$(MSBuildThisFileDirectory)", dir + Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(path))
                path = Path.Combine(dir, path);
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static int Run(string file, string args, string workingDirectory)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) Log.Detail(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log.Detail(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();
            return process.ExitCode;
        }

        private static string Capture(string file, string args)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                });
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return output;
            }
            catch
            {
                return "";
            }
        }
    }
}
