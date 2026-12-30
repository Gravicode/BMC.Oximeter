using System;

namespace BMC.Oximeter
{
    public enum MonitorState { NoSensor, Idle, Measuring, Ready }

    public enum SpO2Level { Unknown, Normal, SlightlyLow, Low, Critical }

    /// <summary>Copy of the monitor state for one UI frame. Preallocated by each UI thread and filled by GetSnapshot.</summary>
    public class VitalSnapshot
    {
        public MonitorState State;
        public int SpO2 = -1;
        public int PulseRate = -1;
        public int SignalStrength;
        public bool WeakSignal;
        public int Progress;
        public SpO2Level Level;
        public bool PulseLow;
        public bool PulseHigh;
        public int LastSpO2 = -1;
        public int LastPulseRate = -1;
        public int BeatCount;
    }

    /// <summary>
    /// Turns raw heartbeat readings into stable values: rejects weak/implausible readings, takes the median
    /// of a sliding window, and only reports a result once the window is stable.
    /// Events arrive on the driver thread; UI threads read through GetSnapshot / CopyPleth.
    /// </summary>
    public class VitalSignsMonitor
    {
        public const int PlethLength = 160;

        private const int WindowSize = 7;
        private const int MinSamplesForResult = 6;
        private const int MaxSamplesBeforeResult = 15;
        private const int MaxStableSpO2Spread = 2;
        private const int MaxStablePulseSpread = 10;
        private const int MinSignalStrength = 2;
        // The module's own averaging needs a few seconds after the finger goes in; early values read low.
        private const long WarmupMs = 5000;
        private const int MinPlausibleSpO2 = 50;
        private const int MinPlausiblePulse = 25;
        private const int MaxPlausiblePulse = 250;
        private const int PulseLowLimit = 60;
        private const int PulseHighLimit = 100;

        private readonly PulseOximeter oxi;
        private readonly object sync = new object();
        private readonly int[] spo2Window = new int[WindowSize];
        private readonly int[] pulseWindow = new int[WindowSize];
        private readonly int[] sortBuffer = new int[WindowSize];
        private readonly int[] pleth = new int[PlethLength];
        private int windowCount, windowHead, acceptedCount;
        private int plethHead;
        private bool plethSkip;
        private MonitorState state = MonitorState.Idle;
        private int spo2 = -1, pulse = -1;
        private int lastSpO2 = -1, lastPulse = -1;
        private int beatCount;
        private long attachedAtMs;

        public VitalSignsMonitor(PulseOximeter oxi)
        {
            this.oxi = oxi;
            this.ClearPleth();

            oxi.ProbeAttached += this.OnProbeAttached;
            oxi.ProbeDetached += this.OnProbeDetached;
            oxi.Heartbeat += this.OnHeartbeat;
            oxi.PlethSample += this.OnPlethSample;

            // The driver thread may have seen a finger before we subscribed.
            if (oxi.IsProbeAttached)
                this.OnProbeAttached(oxi, null);
        }

        public static SpO2Level Classify(int spo2)
        {
            if (spo2 < 0) return SpO2Level.Unknown;
            if (spo2 >= 95) return SpO2Level.Normal;
            if (spo2 >= 91) return SpO2Level.SlightlyLow;
            if (spo2 >= 86) return SpO2Level.Low;
            return SpO2Level.Critical;
        }

        public void GetSnapshot(VitalSnapshot s)
        {
            lock (this.sync)
            {
                bool active = this.state == MonitorState.Measuring || this.state == MonitorState.Ready;

                s.State = this.oxi.IsSensorConnected ? this.state : MonitorState.NoSensor;
                s.SpO2 = this.spo2;
                s.PulseRate = this.pulse;
                s.SignalStrength = this.oxi.SignalStrength;
                s.WeakSignal = active && this.oxi.SignalStrength < MinSignalStrength;
                s.Level = Classify(this.spo2);
                s.PulseLow = this.pulse > 0 && this.pulse < PulseLowLimit;
                s.PulseHigh = this.pulse > PulseHighLimit;
                s.LastSpO2 = this.lastSpO2;
                s.LastPulseRate = this.lastPulse;
                s.BeatCount = this.beatCount;

                if (this.state == MonitorState.Ready)
                    s.Progress = 100;
                else
                {
                    int p = this.acceptedCount * 100 / MinSamplesForResult;
                    s.Progress = p > 95 ? 95 : p; // 100% is reserved for a stable result
                }
            }
        }

        /// <summary>Copies the plethysmogram ring buffer (-1 = no sample) and returns the next write index.</summary>
        public int CopyPleth(int[] destination)
        {
            lock (this.sync)
            {
                Array.Copy(this.pleth, destination, PlethLength);
                return this.plethHead;
            }
        }

        private void OnProbeAttached(PulseOximeter sender, EventArgs e)
        {
            lock (this.sync)
            {
                this.windowCount = 0;
                this.windowHead = 0;
                this.acceptedCount = 0;
                this.spo2 = -1;
                this.pulse = -1;
                this.ClearPleth();
                this.attachedAtMs = Clock.NowMs;
                this.state = MonitorState.Measuring;
            }
        }

        private void OnProbeDetached(PulseOximeter sender, EventArgs e)
        {
            lock (this.sync)
            {
                if (this.state == MonitorState.Ready)
                {
                    this.lastSpO2 = this.spo2;
                    this.lastPulse = this.pulse;
                }

                this.spo2 = -1;
                this.pulse = -1;
                this.state = MonitorState.Idle;
            }
        }

        private void OnHeartbeat(PulseOximeter sender, PulseOximeter.Reading reading)
        {
            lock (this.sync)
            {
                this.beatCount++;

                if (this.state != MonitorState.Measuring && this.state != MonitorState.Ready)
                    return;

                if (Clock.NowMs - this.attachedAtMs < WarmupMs)
                    return;

                // Readings taken with a weak signal (usually motion or poor finger placement) are unreliable.
                if (reading.SignalStrength < MinSignalStrength)
                    return;

                if (reading.SPO2 < MinPlausibleSpO2 || reading.SPO2 > 100 ||
                    reading.PulseRate < MinPlausiblePulse || reading.PulseRate > MaxPlausiblePulse)
                    return;

                this.spo2Window[this.windowHead] = reading.SPO2;
                this.pulseWindow[this.windowHead] = reading.PulseRate;
                this.windowHead = (this.windowHead + 1) % WindowSize;
                if (this.windowCount < WindowSize)
                    this.windowCount++;
                this.acceptedCount++;

                this.spo2 = this.Median(this.spo2Window);
                this.pulse = this.Median(this.pulseWindow);

                if (this.state == MonitorState.Measuring && this.acceptedCount >= MinSamplesForResult &&
                    (this.IsStable() || this.acceptedCount >= MaxSamplesBeforeResult))
                    this.state = MonitorState.Ready;
            }
        }

        private void OnPlethSample(PulseOximeter sender, int value)
        {
            lock (this.sync)
            {
                // Keep every second sample (~30 Hz) so the 160 px trace covers ~5 seconds.
                this.plethSkip = !this.plethSkip;
                if (this.plethSkip)
                    return;

                this.pleth[this.plethHead] = value;
                this.plethHead = (this.plethHead + 1) % PlethLength;
            }
        }

        private void ClearPleth()
        {
            for (int i = 0; i < PlethLength; i++)
                this.pleth[i] = -1;
            this.plethHead = 0;
        }

        private bool IsStable() =>
            this.Spread(this.spo2Window) <= MaxStableSpO2Spread &&
            this.Spread(this.pulseWindow) <= MaxStablePulseSpread;

        private int Median(int[] window)
        {
            int n = this.windowCount;
            for (int i = 0; i < n; i++)
            {
                int v = window[i];
                int j = i - 1;
                while (j >= 0 && this.sortBuffer[j] > v)
                {
                    this.sortBuffer[j + 1] = this.sortBuffer[j];
                    j--;
                }
                this.sortBuffer[j + 1] = v;
            }
            return this.sortBuffer[n / 2];
        }

        private int Spread(int[] window)
        {
            int min = window[0], max = window[0];
            for (int i = 1; i < this.windowCount; i++)
            {
                if (window[i] < min) min = window[i];
                if (window[i] > max) max = window[i];
            }
            return max - min;
        }
    }
}
