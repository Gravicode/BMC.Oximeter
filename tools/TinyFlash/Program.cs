using System;
using System.Collections.Generic;
using System.Linq;
using GHIElectronics.TinyCLR.Debugger.Management;

namespace TinyFlash
{
    internal sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
    }

    internal static class Log
    {
        private static readonly object Sync = new object();
        public static bool Verbose;

        public static void Step(string text) => Write(ConsoleColor.Cyan, "==> " + text);
        public static void Info(string text) => Write(ConsoleColor.Gray, "    " + text);
        public static void Warn(string text) => Write(ConsoleColor.Yellow, "    " + text);
        public static void Error(string text) => Write(ConsoleColor.Red, "error: " + text);
        public static void Ok(string text) => Write(ConsoleColor.Green, "==> " + text);

        public static void Detail(string text)
        {
            if (Verbose || text.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("warning", StringComparison.OrdinalIgnoreCase) >= 0)
                Write(ConsoleColor.DarkGray, "    " + text);
        }

        public static void Device(string text)
        {
            lock (Sync)
            {
                var color = Console.ForegroundColor;
                Console.ForegroundColor = text.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0 ? ConsoleColor.Red : ConsoleColor.White;
                Console.Write(text);
                Console.ForegroundColor = color;
            }
        }

        private static void Write(ConsoleColor color, string text)
        {
            lock (Sync)
            {
                var previous = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine(text);
                Console.ForegroundColor = previous;
            }
        }
    }

    internal static class Program
    {
        private const string Usage = @"TinyFlash - build, deploy and monitor TinyCLR apps (uses the installed TinyCLR Config libraries)

Usage: TinyFlash <command> [project.csproj|folder] [options]

Commands:
  ports                     List connected TinyCLR devices
  info                      Show firmware version and deployed assemblies
  restore  [project]        Download NuGet packages from packages.config
  build    [project]        Build and generate .pe files
  deploy   [project]        Build, deploy and reboot (add --monitor to keep watching output)
  run      [project]        Same as: deploy --monitor
  monitor                   Show Debug.WriteLine output from the device (Ctrl+C to stop)
  reboot   [--cold]         Restart the application (--cold = full hardware reboot)
  pause | resume            Pause / resume the managed application
  erase    --yes            Erase the deployed application

Options:
  --port:<name>             Device to use (default: first one found)
  --config:<Debug|Release>  Build configuration (default: Debug)
  --no-build                Deploy the existing .pe files without rebuilding (deploy/run)
  --wait[:seconds]          Keep retrying the connection (default 30 s). Use it when the running app
                            blocks the debug interface: start the command, then press RESET on the board
  --for:<seconds>           Stop monitoring after this many seconds (monitor/run)
  --verbose                 Show MSBuild and MetadataProcessor output

Without a project argument the single TinyCLR .csproj below the current folder is used.";

        private static int Main(string[] args)
        {
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var positional = new List<string>();
            foreach (string arg in args)
            {
                if (arg.StartsWith("--") || (arg.StartsWith("-") && arg.Length == 2))
                {
                    string[] parts = arg.TrimStart('-').Split(new[] { ':', '=' }, 2);
                    options[parts[0]] = parts.Length > 1 ? parts[1] : "true";
                }
                else
                {
                    positional.Add(arg);
                }
            }

            if (positional.Count == 0 || options.ContainsKey("help") || options.ContainsKey("h"))
            {
                Console.WriteLine(Usage);
                return positional.Count == 0 ? 1 : 0;
            }

            Log.Verbose = options.ContainsKey("verbose");
            string command = positional[0].ToLowerInvariant();
            string project = positional.Count > 1 ? positional[1] : null;
            options.TryGetValue("port", out string port);
            string configuration = options.TryGetValue("config", out string c) ? c : "Debug";
            int duration = options.TryGetValue("for", out string d) && int.TryParse(d, out int ds) ? ds : 0;
            int wait = !options.TryGetValue("wait", out string w) ? 0 : int.TryParse(w, out int seconds) ? seconds : 30;

            try
            {
                switch (command)
                {
                    case "ports":
                        var ports = DeviceSession.ListPorts();
                        if (ports.Count == 0)
                            Log.Warn("No TinyCLR device found.");
                        foreach (MFPortDefinition p in ports)
                            Console.WriteLine($"  {p.Name,-20} {p.Transport,-6} {p.Port}");
                        return 0;

                    case "info":
                        using (var session = DeviceSession.Open(port, wait))
                            session.PrintInfo();
                        return 0;

                    case "restore":
                        ProjectBuilder.Restore(ProjectBuilder.FindProject(project), force: options.ContainsKey("force"));
                        Log.Ok("Packages restored");
                        return 0;

                    case "build":
                        ProjectBuilder.Build(ProjectBuilder.FindProject(project), configuration);
                        Log.Ok("Build succeeded");
                        return 0;

                    case "deploy":
                    case "run":
                    {
                        bool monitor = command == "run" || options.ContainsKey("monitor");
                        var images = options.ContainsKey("no-build")
                            ? LoadExistingImages(ProjectBuilder.FindProject(project), configuration)
                            : ProjectBuilder.Build(ProjectBuilder.FindProject(project), configuration);

                        using var session = DeviceSession.Open(port, wait);
                        if (monitor)
                            session.StartDebugOutput(); // subscribe before reboot to catch the first lines
                        session.Deploy(images, reboot: true);
                        Log.Ok("Deployed");
                        if (monitor)
                            session.Monitor(duration);
                        return 0;
                    }

                    case "monitor":
                        using (var session = DeviceSession.Open(port, wait))
                            session.Monitor(duration);
                        return 0;

                    case "reboot":
                        using (var session = DeviceSession.Open(port, wait))
                            session.Device.Reboot(options.ContainsKey("cold"));
                        Log.Ok("Reboot requested");
                        return 0;

                    case "pause":
                    case "resume":
                        using (var session = DeviceSession.Open(port, wait))
                        {
                            bool ok = command == "pause" ? session.Engine.PauseExecution() : session.Engine.ResumeExecution();
                            if (!ok)
                                throw new ToolException($"Device refused to {command}.");
                        }
                        Log.Ok(command == "pause" ? "Paused" : "Resumed");
                        return 0;

                    case "erase":
                        if (!options.ContainsKey("yes"))
                            throw new ToolException("This erases the deployed application. Re-run with --yes to confirm.");
                        using (var session = DeviceSession.Open(port, wait))
                        {
                            if (!session.Device.Erase(EraseOptions.Deployment))
                                throw new ToolException("Erase failed.");
                        }
                        Log.Ok("Application erased");
                        return 0;

                    default:
                        Log.Error($"Unknown command '{command}'.");
                        Console.WriteLine(Usage);
                        return 1;
                }
            }
            catch (ToolException ex)
            {
                Log.Error(ex.Message);
                return 2;
            }
            catch (Exception ex)
            {
                Log.Error(Log.Verbose ? ex.ToString() : ex.Message + " (use --verbose for details)");
                return 3;
            }
        }

        private static List<KeyValuePair<string, byte[]>> LoadExistingImages(string projectPath, string configuration)
        {
            string peDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(projectPath), "bin", configuration, "pe");
            if (!System.IO.Directory.Exists(peDir))
                throw new ToolException($"No .pe files in {peDir}. Run without --no-build first.");

            return System.IO.Directory.GetFiles(peDir, "*.pe")
                .Select(f =>
                {
                    byte[] raw = System.IO.File.ReadAllBytes(f);
                    byte[] aligned = new byte[(raw.Length + 3) / 4 * 4];
                    Array.Copy(raw, aligned, raw.Length);
                    return new KeyValuePair<string, byte[]>("o" + System.IO.Path.GetFileNameWithoutExtension(f), aligned);
                })
                .ToList();
        }
    }
}
