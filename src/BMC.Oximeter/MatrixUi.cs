namespace BMC.Oximeter
{
    /// <summary>Frame-based animations for the 32x8 LED matrix, chosen by the monitor state.</summary>
    class MatrixUi
    {
        public const int Cols = 32;
        public const int Rows = 8;
        private const int CharAdvance = 6; // BasicGraphics 5x8 font + 1 px spacing
        private const int AlternateMs = 3000;

        // Idle attract loop: the prompt alternates with the original messages
        private static readonly string[] IdleMessages =
        {
            "MASUKKAN JARI",
            "THIS IS A PLACE OF THE CHAMP",
            "MASUKKAN JARI",
            "READ QURAN ALL THE TIME",
            "MASUKKAN JARI",
            "SALAT ON TIME",
            "MASUKKAN JARI",
            "GOD WILL LOVE YOU",
        };

        private static readonly string[] HeartShape =
        {
            ".##.##.",
            "#######",
            "#######",
            ".#####.",
            "..###..",
            "...#...",
        };

        private readonly LedMatrix matrix;
        private int frame;
        private int messageIndex;
        private int scrollX = Cols;
        private int scannerPos;
        private int scannerDir = 1;
        private int lastBeatCount;
        private long beatAt;

        public MatrixUi(LedMatrix matrix)
        {
            this.matrix = matrix;
        }

        public void Render(VitalSnapshot s, long now)
        {
            this.frame++;
            if (s.BeatCount != this.lastBeatCount)
            {
                this.lastBeatCount = s.BeatCount;
                this.beatAt = now;
            }

            this.matrix.Clear();

            switch (s.State)
            {
                case MonitorState.NoSensor:
                    if ((this.frame / 10) % 2 == 0)
                        this.matrix.DrawString("ERR", LedMatrix.ColorFromRgb(255, 0, 0), 7, 0);
                    break;
                case MonitorState.Idle:
                    this.DrawIdle();
                    break;
                case MonitorState.Measuring:
                    this.DrawMeasuring(s, now);
                    break;
                default:
                    this.DrawResult(s, now);
                    break;
            }

            this.matrix.Flush();
        }

        private void DrawIdle()
        {
            string message = IdleMessages[this.messageIndex];

            // Each letter gets its own hue and the rainbow flows along the text
            for (int i = 0; i < message.Length; i++)
            {
                int x = this.scrollX + i * CharAdvance;
                if (x <= -CharAdvance || x >= Cols || message[i] == ' ')
                    continue;
                this.matrix.DrawString(message.Substring(i, 1), LedMatrix.Wheel(this.frame * 4 + i * 20), x, 0);
            }

            this.scrollX--;
            if (this.scrollX < -message.Length * CharAdvance)
            {
                this.messageIndex = (this.messageIndex + 1) % IdleMessages.Length;
                this.scrollX = Cols;
            }
        }

        private void DrawMeasuring(VitalSnapshot s, long now)
        {
            // Scanner sweeping back and forth with a fading tail; it flashes red on every heartbeat
            this.scannerPos += this.scannerDir;
            if (this.scannerPos <= 0 || this.scannerPos >= Cols - 1)
                this.scannerDir = -this.scannerDir;

            bool beat = now - this.beatAt < 150;
            for (int x = 0; x < Cols; x++)
            {
                int d = x - this.scannerPos;
                if (d < 0) d = -d;
                if (d > 4) continue;

                int level = 255 >> d;
                uint color;
                if (beat)
                    color = LedMatrix.ColorFromRgb((byte)level, 0, (byte)(level / 4));
                else if (s.WeakSignal)
                    color = LedMatrix.ColorFromRgb((byte)level, (byte)(level / 2), 0);
                else
                    color = LedMatrix.ColorFromRgb(0, (byte)(level / 2), (byte)level);

                for (int y = 0; y < 6; y++)
                    this.matrix.SetPixel(x, y, color);
            }

            // Progress bar on the bottom row
            int width = s.Progress * Cols / 100;
            uint barColor = LedMatrix.ColorFromRgb(0, 180, 60);
            for (int x = 0; x < width; x++)
                this.matrix.SetPixel(x, Rows - 1, barColor);
        }

        private void DrawResult(VitalSnapshot s, long now)
        {
            if (s.SpO2 < 0 || s.PulseRate < 0)
                return;

            // Alternate SpO2 / pulse, each new value slides in from the bottom
            bool showSpO2 = (now / AlternateMs) % 2 == 0;
            int into = (int)(now % AlternateMs);
            int slide = into < 200 ? Rows - into / 25 : 0;

            string text;
            uint color;
            if (showSpO2)
            {
                text = s.SpO2 + "%";
                color = LevelColor(s.Level);
            }
            else
            {
                text = s.PulseRate.ToString();
                color = (s.PulseLow || s.PulseHigh)
                    ? LedMatrix.ColorFromRgb(255, 120, 0)
                    : LedMatrix.ColorFromRgb(255, 60, 120);
            }

            this.matrix.DrawString(text, color, 0, slide);

            // Heart flashes bright on each beat and fades out
            int age = (int)(now - this.beatAt);
            int level = age < 300 ? 255 - age * 200 / 300 : 55;
            this.DrawHeart(25, 1, LedMatrix.ColorFromRgb((byte)level, 0, (byte)(level / 6)));
        }

        private void DrawHeart(int x, int y, uint color)
        {
            for (int row = 0; row < HeartShape.Length; row++)
            {
                string line = HeartShape[row];
                for (int col = 0; col < line.Length; col++)
                    if (line[col] == '#')
                        this.matrix.SetPixel(x + col, y + row, color);
            }
        }

        private static uint LevelColor(SpO2Level level)
        {
            switch (level)
            {
                case SpO2Level.Normal: return LedMatrix.ColorFromRgb(0, 255, 60);
                case SpO2Level.SlightlyLow: return LedMatrix.ColorFromRgb(255, 200, 0);
                case SpO2Level.Low: return LedMatrix.ColorFromRgb(255, 100, 0);
                default: return LedMatrix.ColorFromRgb(255, 0, 0);
            }
        }
    }
}
