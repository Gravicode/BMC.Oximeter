using System.Drawing;
using System.Threading;

namespace BMC.Oximeter
{
    /// <summary>Draws every LCD screen (160x128 ST7735) into the off-screen Graphics buffer, then flushes it.</summary>
    class LcdUi
    {
        public const int Width = 160;
        public const int Height = 128;

        private const int CharWidth = 7; // approximate NinaB advance, only used for centering
        private const int HeaderHeight = 16;

        // Seven-segment digits
        private const int DigitPitch = 18;
        private const int DigitsY = 36;
        private const int SpO2DigitsX = 6;
        private const int PulseDigitsX = 92;
        private const int SegDash = 10;
        private const int SegBlank = 11;
        // gfedcba bit masks for 0-9, dash, blank
        private static readonly byte[] SegmentMasks = { 0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F, 0x40, 0x00 };
        // Segment rectangles a..g for a 14x28 digit, 3 px thick
        private static readonly int[] SegX = { 1, 11, 11, 1, 0, 0, 1 };
        private static readonly int[] SegY = { 0, 1, 14, 25, 14, 1, 13 };
        private static readonly int[] SegW = { 12, 3, 3, 12, 3, 3, 12 };
        private static readonly int[] SegH = { 3, 13, 13, 3, 13, 13, 3 };

        // Plethysmogram trace
        private const int WaveTop = 72;
        private const int WaveHeight = 30;
        private const int WaveGap = 8;

        private const int BannerTop = 106;

        private static readonly string[] HeartShape =
        {
            ".##...##.",
            "####.####",
            "#########",
            "#########",
            ".#######.",
            "..#####..",
            "...###...",
            "....#....",
        };

        private readonly Graphics g;
        private readonly Font font;

        private readonly SolidBrush white = MakeBrush(255, 255, 255);
        private readonly SolidBrush gray = MakeBrush(130, 130, 140);
        private readonly SolidBrush darkGray = MakeBrush(60, 60, 70);
        private readonly SolidBrush segOff = MakeBrush(28, 30, 38);
        private readonly SolidBrush headerBg = MakeBrush(10, 40, 80);
        private readonly SolidBrush errorBg = MakeBrush(110, 0, 0);
        private readonly SolidBrush cyan = MakeBrush(0, 220, 255);
        private readonly SolidBrush cyanDark = MakeBrush(0, 70, 100);
        private readonly SolidBrush red = MakeBrush(255, 40, 60);
        private readonly SolidBrush redDark = MakeBrush(90, 0, 15);
        private readonly SolidBrush pink = MakeBrush(255, 90, 120);
        private readonly SolidBrush green = MakeBrush(40, 255, 100);
        private readonly SolidBrush greenDark = MakeBrush(0, 70, 25);
        private readonly SolidBrush yellow = MakeBrush(255, 220, 0);
        private readonly SolidBrush yellowDark = MakeBrush(80, 65, 0);
        private readonly SolidBrush orange = MakeBrush(255, 130, 0);
        private readonly SolidBrush orangeDark = MakeBrush(90, 40, 0);
        private readonly SolidBrush progressBg = MakeBrush(10, 25, 50);
        private readonly SolidBrush progressFill = MakeBrush(0, 90, 150);

        private readonly Pen separatorPen = new Pen(Color.FromArgb(255, 40, 45, 60));
        private readonly Pen wavePen = new Pen(Color.FromArgb(255, 40, 255, 100));
        private readonly Pen[] ringPens =
        {
            new Pen(Color.FromArgb(255, 0, 220, 255)),
            new Pen(Color.FromArgb(255, 0, 150, 190)),
            new Pen(Color.FromArgb(255, 0, 90, 120)),
            new Pen(Color.FromArgb(255, 0, 45, 65)),
        };
        private readonly Color gridColor = Color.FromArgb(255, 30, 50, 40);

        private int frame;
        private int shownSpO2 = -1, shownPulse = -1;
        private int lastBeatCount;
        private long heartPulseUntil;
        private bool waveScaleSet;
        private int waveMin, waveMax;

        public LcdUi(Graphics graphics, Font font)
        {
            this.g = graphics;
            this.font = font;
        }

        private static SolidBrush MakeBrush(int r, int g, int b) => new SolidBrush(Color.FromArgb(255, r, g, b));

        public void ShowSplash()
        {
            const int frames = 24;
            for (int f = 0; f < frames; f++)
            {
                this.g.Clear();

                int scale = (f % 8) < 2 ? 5 : 4; // heart "pumps" twice per second
                this.DrawHeart(80 - 9 * scale / 2, 38 - 8 * scale / 2, scale, this.red);

                this.DrawCentered("BMC Oximeter", 72, this.white);
                this.DrawCentered("TinyCLR OS", 88, this.gray);

                this.g.FillRectangle(this.segOff, 20, 112, 120, 4);
                this.g.FillRectangle(this.cyan, 20, 112, 120 * (f + 1) / frames, 4);

                this.g.Flush();
                Thread.Sleep(80);
            }
        }

        public void Render(VitalSnapshot s, int[] pleth, int plethHead, long now)
        {
            this.frame++;
            if (s.BeatCount != this.lastBeatCount)
            {
                this.lastBeatCount = s.BeatCount;
                this.heartPulseUntil = now + 180;
            }

            this.g.Clear();

            switch (s.State)
            {
                case MonitorState.NoSensor:
                    this.ResetMeasurementView();
                    this.DrawNoSensor();
                    break;
                case MonitorState.Idle:
                    this.ResetMeasurementView();
                    this.DrawIdle(s);
                    break;
                default:
                    this.DrawMeasurement(s, pleth, plethHead, now);
                    break;
            }

            this.g.Flush();
        }

        private void ResetMeasurementView()
        {
            this.shownSpO2 = -1;
            this.shownPulse = -1;
            this.waveScaleSet = false;
        }

        // ---------------------------------------------------------------- screens

        private void DrawNoSensor()
        {
            this.DrawHeader("SENSOR ERROR", this.errorBg, null);

            bool on = (this.frame / 5) % 2 == 0;
            this.g.FillEllipse(on ? this.red : this.redDark, 62, 22, 36, 36);
            this.g.FillRectangle(this.white, 78, 29, 4, 14);
            this.g.FillRectangle(this.white, 78, 46, 4, 4);

            this.DrawCentered("Sensor tidak", 66, this.white);
            this.DrawCentered("terdeteksi", 80, this.white);
            this.DrawCentered("Cek kabel ke UART3", 108, this.gray);
        }

        private void DrawIdle(VitalSnapshot s)
        {
            this.DrawHeader("BMC OXIMETER", this.headerBg, s);

            // Ripples radiating from the finger icon
            const int cx = 80, cy = 50;
            for (int k = 0; k < 3; k++)
            {
                int r = (this.frame * 2 + k * 8) % 22;
                int radius = 10 + r;
                this.g.DrawEllipse(this.ringPens[r * 4 / 22], cx - radius, cy - radius, radius * 2, radius * 2);
            }

            // Finger pointing up, with a nail
            this.g.FillEllipse(this.white, cx - 6, cy - 12, 12, 12);
            this.g.FillRectangle(this.white, cx - 6, cy - 6, 12, 16);
            this.g.FillEllipse(this.cyanDark, cx - 3, cy - 10, 6, 5);

            this.DrawCentered("Masukkan jari", 84, (this.frame / 8) % 2 == 0 ? this.white : this.cyan);
            this.DrawCentered("ke dalam sensor", 98, this.gray);

            if (s.LastSpO2 > 0)
                this.DrawCentered("Terakhir: " + s.LastSpO2 + "%  " + s.LastPulseRate + "bpm", 113, this.cyan);
        }

        private void DrawMeasurement(VitalSnapshot s, int[] pleth, int plethHead, long now)
        {
            this.DrawHeader("BMC OXIMETER", this.headerBg, s);
            bool ready = s.State == MonitorState.Ready;

            this.g.DrawString("SpO2", this.font, this.cyan, 4, 18);
            this.g.DrawString("BPM", this.font, this.pink, 92, 18);
            this.g.DrawLine(this.separatorPen, 82, 20, 82, 66);

            // Values roll smoothly towards the new reading
            this.shownSpO2 = Approach(this.shownSpO2, s.SpO2);
            this.shownPulse = Approach(this.shownPulse, s.PulseRate);

            // While measuring the values are provisional, so they are shown in white instead of the status color
            SolidBrush spo2Brush = ready ? this.LevelForeground(s.Level) : this.white;
            SolidBrush pulseBrush = !ready ? this.white : (s.PulseLow || s.PulseHigh) ? this.orange : this.pink;

            this.DrawNumber(this.shownSpO2, SpO2DigitsX, DigitsY, spo2Brush);
            this.g.DrawString("%", this.font, spo2Brush, 62, 50);
            this.DrawNumber(this.shownPulse, PulseDigitsX, DigitsY, pulseBrush);

            if (now < this.heartPulseUntil)
                this.DrawHeart(138, 17, 2, this.red);
            else
                this.DrawHeart(142, 21, 1, this.redDark);

            this.DrawWave(pleth, plethHead);
            this.DrawBanner(s, now);
        }

        // ---------------------------------------------------------------- widgets

        private void DrawHeader(string title, SolidBrush background, VitalSnapshot s)
        {
            this.g.FillRectangle(background, 0, 0, Width, HeaderHeight);
            this.g.DrawString(title, this.font, this.white, 4, 1);

            if (s == null)
                return;

            bool finger = s.State == MonitorState.Measuring || s.State == MonitorState.Ready;
            this.g.FillEllipse(finger ? this.green : this.darkGray, 120, 5, 6, 6);

            int bars = 0;
            if (finger)
            {
                if (s.SignalStrength >= 1) bars++;
                if (s.SignalStrength >= 4) bars++;
                if (s.SignalStrength >= 7) bars++;
                if (s.SignalStrength >= 10) bars++;
            }

            for (int i = 0; i < 4; i++)
            {
                int h = 3 + i * 3;
                this.g.FillRectangle(i < bars ? this.cyan : this.segOff, 132 + i * 6, 14 - h, 4, h);
            }
        }

        private void DrawBanner(VitalSnapshot s, long now)
        {
            int bannerHeight = Height - BannerTop;

            if (!s.WeakSignal && s.State == MonitorState.Measuring)
            {
                this.g.FillRectangle(this.progressBg, 0, BannerTop, Width, bannerHeight);
                int w = s.Progress * Width / 100;
                if (w > 0)
                    this.g.FillRectangle(this.progressFill, 0, BannerTop, w, bannerHeight);

                // Shimmer sweeping across the filled part
                if (w > 6)
                {
                    int shimmer = (this.frame * 6) % w;
                    this.g.FillRectangle(this.cyanDark, shimmer, BannerTop, 6 > w - shimmer ? w - shimmer : 6, bannerHeight);
                }

                this.g.DrawString("Mengukur... " + s.Progress + "%", this.font, this.white, 6, BannerTop + 4);
                return;
            }

            SolidBrush bg, fg;
            string text;

            if (s.WeakSignal)
            {
                bg = this.orangeDark;
                fg = this.orange;
                text = "Sinyal lemah, diam ya";
            }
            else if ((s.PulseLow || s.PulseHigh) && (now / 2000) % 2 == 1)
            {
                bg = this.orangeDark;
                fg = this.orange;
                text = s.PulseHigh ? "Nadi cepat (>100)" : "Nadi lambat (<60)";
            }
            else
            {
                switch (s.Level)
                {
                    case SpO2Level.Normal:
                        bg = this.greenDark; fg = this.green; text = "SpO2 Normal";
                        break;
                    case SpO2Level.SlightlyLow:
                        bg = this.yellowDark; fg = this.yellow; text = "SpO2 agak rendah";
                        break;
                    case SpO2Level.Low:
                        bg = this.orangeDark; fg = this.orange; text = "SpO2 rendah";
                        break;
                    default:
                        bool flash = (now / 400) % 2 == 0;
                        bg = flash ? this.red : this.redDark;
                        fg = this.white;
                        text = (now / 2000) % 2 == 0 ? "SANGAT RENDAH!" : "Cari bantuan medis";
                        break;
                }
            }

            this.g.FillRectangle(bg, 0, BannerTop, Width, bannerHeight);
            this.g.DrawString(text, this.font, fg, 6, BannerTop + 4);
        }

        /// <summary>Hospital-monitor style sweep: samples are drawn in place and a gap travels ahead of the newest one.</summary>
        private void DrawWave(int[] pleth, int head)
        {
            for (int y = WaveTop; y <= WaveTop + WaveHeight; y += 10)
                for (int x = 0; x < Width; x += 4)
                    this.g.SetPixel(x, y, this.gridColor);

            int n = pleth.Length;
            int min = int.MaxValue, max = int.MinValue;
            for (int i = 0; i < n; i++)
            {
                int v = pleth[i];
                if (v < 0) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }

            if (max < min)
                return; // no samples yet

            if (max - min < 8)
            {
                int mid = (max + min) / 2;
                min = mid - 4;
                max = mid + 4;
            }

            // Ease the auto-scale so the trace does not jump when a big beat enters or leaves the window
            if (!this.waveScaleSet)
            {
                this.waveMin = min;
                this.waveMax = max;
                this.waveScaleSet = true;
            }
            else
            {
                this.waveMin = Ease(this.waveMin, min, 4);
                this.waveMax = Ease(this.waveMax, max, 4);
                if (this.waveMax <= this.waveMin)
                    this.waveMax = this.waveMin + 1;
            }

            int prevY = -1;
            for (int x = 0; x < n && x < Width; x++)
            {
                int dist = x - head;
                if (dist < 0) dist += n;
                int v = pleth[x];
                if (dist < WaveGap || v < 0)
                {
                    prevY = -1;
                    continue;
                }

                int y = this.WaveY(v);
                if (prevY >= 0)
                    this.g.DrawLine(this.wavePen, x - 1, prevY, x, y);
                prevY = y;
            }

            int last = head == 0 ? n - 1 : head - 1;
            if (pleth[last] >= 0)
                this.g.FillEllipse(this.white, last - 2, this.WaveY(pleth[last]) - 2, 5, 5);
        }

        private int WaveY(int v)
        {
            int y = WaveTop + WaveHeight - (v - this.waveMin) * WaveHeight / (this.waveMax - this.waveMin);
            if (y < WaveTop) return WaveTop;
            if (y > WaveTop + WaveHeight) return WaveTop + WaveHeight;
            return y;
        }

        private void DrawNumber(int value, int x, int y, SolidBrush on)
        {
            if (value < 0)
            {
                // "- - -" with a highlight chasing across while waiting for the first reading
                int active = (this.frame / 3) % 3;
                for (int i = 0; i < 3; i++)
                    this.DrawDigit(x + i * DigitPitch, y, SegDash, i == active ? this.white : this.darkGray);
                return;
            }

            if (value > 999) value = 999;
            this.DrawDigit(x, y, value >= 100 ? value / 100 : SegBlank, on);
            this.DrawDigit(x + DigitPitch, y, value >= 10 ? (value / 10) % 10 : SegBlank, on);
            this.DrawDigit(x + 2 * DigitPitch, y, value % 10, on);
        }

        private void DrawDigit(int x, int y, int code, SolidBrush on)
        {
            int mask = SegmentMasks[code];
            for (int seg = 0; seg < 7; seg++)
            {
                SolidBrush brush = ((mask >> seg) & 1) != 0 ? on : this.segOff;
                this.g.FillRectangle(brush, x + SegX[seg], y + SegY[seg], SegW[seg], SegH[seg]);
            }
        }

        private void DrawHeart(int x, int y, int scale, SolidBrush brush)
        {
            for (int row = 0; row < HeartShape.Length; row++)
            {
                string line = HeartShape[row];
                for (int col = 0; col < line.Length; col++)
                    if (line[col] == '#')
                        this.g.FillRectangle(brush, x + col * scale, y + row * scale, scale, scale);
            }
        }

        private void DrawCentered(string text, int y, SolidBrush brush)
        {
            int x = (Width - text.Length * CharWidth) / 2;
            this.g.DrawString(text, this.font, brush, x < 0 ? 0 : x, y);
        }

        private SolidBrush LevelForeground(SpO2Level level)
        {
            switch (level)
            {
                case SpO2Level.Normal: return this.green;
                case SpO2Level.SlightlyLow: return this.yellow;
                case SpO2Level.Low: return this.orange;
                case SpO2Level.Critical: return this.red;
                default: return this.white;
            }
        }

        /// <summary>Counts up from 0 the first time a value appears, then rolls towards new targets.</summary>
        private static int Approach(int current, int target)
        {
            if (target < 0) return -1;
            if (current < 0) current = 0;
            return Ease(current, target, 3);
        }

        private static int Ease(int current, int target, int divisor)
        {
            int diff = target - current;
            if (diff == 0) return current;
            int step = diff / divisor;
            if (step == 0) step = diff > 0 ? 1 : -1;
            return current + step;
        }
    }
}
