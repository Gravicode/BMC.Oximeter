using GHIElectronics.TinyCLR.Devices.Uart;
using GHIElectronics.TinyCLR.Pins;
using System;
using System.Diagnostics;
using System.Threading;

namespace BMC.Oximeter
{
    /// <summary>
    /// Driver for the BCI-protocol pulse oximeter module (port of the .NET Gadgeteer PulseOximeter driver).
    /// The module streams 5-byte frames at ~60 Hz over UART (4800 baud, 8E1):
    ///   byte 0: bit7 = sync (1), bit6 = pulse beep, bit0-3 = signal strength
    ///   byte 1: plethysmogram sample (bit0-6)
    ///   byte 2: bit4 = no finger, bit6 = pulse rate bit 7
    ///   byte 3: pulse rate bit0-6
    ///   byte 4: SpO2 bit0-6
    /// Only byte 0 has bit 7 set, which is used to resynchronise after lost bytes.
    /// </summary>
    public class PulseOximeter
    {
        private const int FrameLength = 5;
        // ~200 ms of "no finger" frames before reporting a detach, so a slightly moving finger does not flicker.
        private const int DetachDebounceFrames = 12;
        // No frames for this long means the module is unplugged or not powered.
        private const long FrameTimeoutMs = 1500;

        private readonly UartController serialPort;
        private readonly Thread workerThread;
        private readonly byte[] frame = new byte[FrameLength];
        private int frameIndex;
        private int missingFingerFrames;
        private long lastFrameMs;

        /// <summary>Represents the delegate used for the Heartbeat event.</summary>
        public delegate void HeartbeatEventHandler(PulseOximeter sender, Reading e);

        /// <summary>Represents the delegate used for the ProbeAttached event.</summary>
        public delegate void ProbeAttachedEventHandler(PulseOximeter sender, EventArgs e);

        /// <summary>Represents the delegate used for the ProbeDetached event.</summary>
        public delegate void ProbeDetachedEventHandler(PulseOximeter sender, EventArgs e);

        /// <summary>Represents the delegate used for the PlethSample event.</summary>
        public delegate void PlethSampleEventHandler(PulseOximeter sender, int value);

        /// <summary>Raised when the module detects a heartbeat with a valid reading.</summary>
        public event HeartbeatEventHandler Heartbeat;

        /// <summary>Raised when the module detects that the probe is placed on a finger.</summary>
        public event ProbeAttachedEventHandler ProbeAttached;

        /// <summary>Raised when the module detects that the probe is removed from a finger.</summary>
        public event ProbeDetachedEventHandler ProbeDetached;

        /// <summary>Raised for every frame while a finger is present, with the plethysmogram sample (0-127).</summary>
        public event PlethSampleEventHandler PlethSample;

        /// <summary>Whether the PulseOximeter's probe is attached to a finger.</summary>
        public bool IsProbeAttached { get; private set; }

        /// <summary>Signal strength of the most recent frame (0-15).</summary>
        public int SignalStrength { get; private set; }

        /// <summary>Whether frames are currently being received from the module.</summary>
        public bool IsSensorConnected => this.lastFrameMs != 0 && Clock.NowMs - this.lastFrameMs < FrameTimeoutMs;

        /// <summary>The most recent valid reading from the pulse oximeter</summary>
        public Reading LastReading { get; private set; }

        /// <summary>Constructs a new instance and starts reading frames on a background thread.</summary>
        /// <param name="uartName">The UART the module is connected to.</param>
        public PulseOximeter(string uartName = SC20100.UartPort.Uart1)
        {
            this.serialPort = UartController.FromName(uartName);
            this.serialPort.SetActiveSettings(new UartSetting()
            {
                BaudRate = 4800,
                DataBits = 8,
                Parity = UartParity.Even,
                StopBits = UartStopBitCount.One,
                Handshaking = UartHandshake.None,
            });
            this.serialPort.Enable();

            this.workerThread = new Thread(this.DoWork);
            this.workerThread.Start();
        }

        private void DoWork()
        {
            var rx = new byte[64];

            while (true)
            {
                try
                {
                    int available = this.serialPort.BytesToRead;
                    if (available <= 0)
                    {
                        this.CheckTimeout();
                        Thread.Sleep(5);
                        continue;
                    }

                    if (available > rx.Length)
                        available = rx.Length;

                    int read = this.serialPort.Read(rx, 0, available);
                    for (int i = 0; i < read; i++)
                        this.ProcessByte(rx[i]);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("UART error: " + ex.Message);
                    this.frameIndex = 0;
                    Thread.Sleep(50);
                }
            }
        }

        private void ProcessByte(byte b)
        {
            if ((b & 0x80) != 0)
            {
                // Sync byte always starts a new frame, dropping any partial one.
                this.frame[0] = b;
                this.frameIndex = 1;
                return;
            }

            if (this.frameIndex == 0)
                return; // waiting for sync

            this.frame[this.frameIndex++] = b;
            if (this.frameIndex == FrameLength)
            {
                this.frameIndex = 0;
                this.ProcessFrame();
            }
        }

        private void ProcessFrame()
        {
            this.lastFrameMs = Clock.NowMs;
            this.SignalStrength = this.frame[0] & 0x0F;

            bool fingerPresent = ((this.frame[2] >> 4) & 0x1) == 0;
            if (!fingerPresent)
            {
                if (this.IsProbeAttached && ++this.missingFingerFrames >= DetachDebounceFrames)
                    this.SetDetached();
                return;
            }

            this.missingFingerFrames = 0;
            if (!this.IsProbeAttached)
            {
                this.IsProbeAttached = true;
                this.ProbeAttached?.Invoke(this, null);
            }

            this.PlethSample?.Invoke(this, this.frame[1] & 0x7F);

            bool beat = ((this.frame[0] >> 6) & 0x1) == 1;
            if (!beat)
                return;

            int pulseRate = ((this.frame[2] << 1) & 0x80) | (this.frame[3] & 0x7F);
            int spO2 = this.frame[4] & 0x7F;

            // 255 / 127 are the module's "no value yet" markers.
            if (pulseRate == 255 || spO2 == 127)
                return;

            this.LastReading = new Reading(pulseRate, spO2, this.SignalStrength);
            this.Heartbeat?.Invoke(this, this.LastReading);
        }

        private void CheckTimeout()
        {
            if (this.IsProbeAttached && !this.IsSensorConnected)
            {
                Debug.WriteLine("Sensor stopped sending frames");
                this.SetDetached();
            }
        }

        private void SetDetached()
        {
            this.missingFingerFrames = 0;
            this.IsProbeAttached = false;
            this.ProbeDetached?.Invoke(this, null);
        }

        /// <summary>A class representing a pulse oximeter reading</summary>
        public class Reading
        {
            /// <summary>The pulse rate automatically averaged over time.</summary>
            public int PulseRate { get; private set; }

            /// <summary>The oxygen saturation between 0 and 100.</summary>
            public int SPO2 { get; private set; }

            /// <summary>The signal strength between 0 and 15.</summary>
            public int SignalStrength { get; private set; }

            internal Reading(int pulseRate, int spo2, int signalStrength)
            {
                this.PulseRate = pulseRate;
                this.SignalStrength = signalStrength;
                this.SPO2 = spo2;
            }
        }
    }
}
