using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GHIElectronics.TinyCLR.Debugger;
using GHIElectronics.TinyCLR.Debugger.Management;

namespace TinyFlash
{
    /// <summary>A debug-interface connection to a TinyCLR device, via the same MFDeploy API TinyCLR Config uses.</summary>
    internal sealed class DeviceSession : IDisposable
    {
        private readonly MFDeploy deploy;
        private int lastProgressPercent = -1;
        private bool printingDebugText;

        public MFDevice Device { get; private set; }
        public MFPortDefinition Port { get; }
        public Engine Engine => this.Device.DbgEngine;

        private DeviceSession(MFDeploy deploy, MFPortDefinition port, MFDevice device)
        {
            this.deploy = deploy;
            this.Port = port;
            this.Device = device;
            this.Device.OnProgress += this.OnProgress;
        }

        public static IList<MFPortDefinition> ListPorts()
        {
            using var deploy = new MFDeploy();
            return deploy.EnumPorts(TransportType.USB).ToList();
        }

        /// <summary>
        /// Connects to the device. With waitSeconds &gt; 0 it keeps retrying, which allows catching the board right
        /// after RESET when the running application otherwise keeps the debug interface from answering.
        /// </summary>
        public static DeviceSession Open(string portFilter, int waitSeconds = 0)
        {
            var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
            bool announced = false;

            while (true)
            {
                try
                {
                    return OpenOnce(portFilter, quiet: announced);
                }
                catch (Exception ex) when (waitSeconds > 0 && DateTime.UtcNow < deadline &&
                                           (ex is MFDeviceNoResponseException || ex is ToolException))
                {
                    if (!announced)
                    {
                        Log.Warn($"{ex.Message} Waiting up to {waitSeconds}s, press RESET on the board now...");
                        announced = true;
                    }
                    Thread.Sleep(200);
                }
            }
        }

        private static DeviceSession OpenOnce(string portFilter, bool quiet)
        {
            var deploy = new MFDeploy();
            try
            {
                var ports = deploy.EnumPorts(TransportType.USB);
                if (ports.Count == 0)
                    throw new ToolException("No TinyCLR device found on USB.");

                MFPortDefinition port;
                if (string.IsNullOrEmpty(portFilter))
                {
                    port = ports[0];
                    if (ports.Count > 1 && !quiet)
                        Log.Warn($"Several devices found, using {port.Name}. Pick one with --port.");
                }
                else
                {
                    port = ports.FirstOrDefault(p => p.Name.Equals(portFilter, StringComparison.OrdinalIgnoreCase))
                        ?? ports.FirstOrDefault(p => p.Name.IndexOf(portFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? throw new ToolException($"No device matching '{portFilter}'. Available: {string.Join(", ", ports.Select(p => p.Name))}");
                }

                if (!quiet)
                    Log.Step($"Connecting to {port.Name}");
                MFDevice device = deploy.Connect(port)
                    ?? throw new ToolException($"Unable to open {port.Name}. Close TinyCLR Config / Visual Studio if they are attached.");
                if (!device.Connect(2000, tryConnect: false))
                {
                    device.Dispose();
                    throw new ToolException($"{port.Name} did not answer on the debug interface.");
                }

                if (quiet)
                    Log.Step($"Connected to {port.Name}");
                return new DeviceSession(deploy, port, device);
            }
            catch
            {
                deploy.Dispose();
                throw;
            }
        }

        public void PrintInfo()
        {
            var info = this.Device.MFDeviceInfo;
            Console.WriteLine($"  Device       : {info.HalDeviceName} ({info.HalManufacturerName})");
            Console.WriteLine($"  Firmware     : {info.SolutionBuildVersion}");
            Console.WriteLine($"  HAL / CLR    : {info.HalBuildVersion} / {info.ClrBuildVersion}");
            Console.WriteLine($"  Serial       : {info.ModuleSerialNumber}");
            Console.WriteLine($"  Assemblies   :");
            foreach (var assembly in info.Assemblies.OrderBy(a => a.Name))
                Console.WriteLine($"    {assembly.Name,-50} {assembly.Version}");
        }

        public void Deploy(List<KeyValuePair<string, byte[]>> images, bool reboot)
        {
            Log.Step($"Deploying to {this.Port.Name}");
            bool ok = this.Engine.Deployment_Execute(images, reboot, message => Log.Info(message));
            if (!ok)
                throw new ToolException("Deployment failed.");
        }

        /// <summary>
        /// Streams Debug.WriteLine output (and unhandled exception reports) until Ctrl+C.
        /// Pings the device every few seconds and reports when it stops / starts answering again.
        /// </summary>
        public void Monitor(int seconds = 0)
        {
            var stop = new ManualResetEvent(false);
            ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Set(); };
            Console.CancelKeyPress += onCancel;
            this.StartDebugOutput();

            Log.Step($"Monitoring debug output from {this.Port.Name} (Ctrl+C to stop)");
            var started = DateTime.UtcNow;
            bool responsive = true;
            try
            {
                while (!stop.WaitOne(3000))
                {
                    if (seconds > 0 && (DateTime.UtcNow - started).TotalSeconds >= seconds)
                        break;

                    bool alive;
                    try { alive = this.Device.Ping() != PingConnectionType.NoConnection; }
                    catch { alive = false; }

                    if (alive != responsive)
                    {
                        responsive = alive;
                        double t = (DateTime.UtcNow - started).TotalSeconds;
                        if (alive)
                            Log.Ok($"[{t:F0}s] device is answering again");
                        else
                            Log.Warn($"[{t:F0}s] device stopped answering the debug interface (application hung or starving the debugger?)");
                    }
                }
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        }

        /// <summary>Starts printing device debug output; safe to call more than once.</summary>
        public void StartDebugOutput()
        {
            if (this.printingDebugText)
                return;
            this.printingDebugText = true;
            this.Device.OnDebugText += this.OnDebugText;
        }

        private void OnDebugText(object sender, DebugOutputEventArgs e)
        {
            Log.Device(e.Text);
        }

        private void OnProgress(long value, long total, string status)
        {
            if (total <= 0)
                return;

            int percent = (int)(value * 100 / total);
            if (percent / 10 == this.lastProgressPercent / 10 && percent != 100)
                return;

            this.lastProgressPercent = percent;
            Log.Detail($"{percent,3}% {status}");
        }

        public void Dispose()
        {
            if (this.Device != null)
            {
                this.Device.OnProgress -= this.OnProgress;
                this.Device.OnDebugText -= this.OnDebugText;
                try { this.Device.Disconnect(); } catch { }
                this.Device.Dispose();
                this.Device = null;
            }

            this.deploy.Dispose();
        }
    }
}
