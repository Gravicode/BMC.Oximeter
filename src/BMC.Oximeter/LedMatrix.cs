using GHIElectronics.TinyCLR.Devices.Gpio;
using GHIElectronics.TinyCLR.Drivers.BasicGraphics;
using GHIElectronics.TinyCLR.Drivers.Worldsemi.WS2812;

namespace BMC.Oximeter
{
    /// <summary>WS2812 matrix wired as a serpentine strip (column-major, odd columns run bottom-to-top).</summary>
    class LedMatrix : BasicGraphics
    {
        private uint row, column;
        WS2812Controller leds;

        /// <summary>Global brightness 0-255. Keeps 256 LEDs well within the supply's current budget.</summary>
        public int Brightness { get; set; } = 40;

        public LedMatrix(GpioPin pin, uint column, uint row)
        {
            this.row = row;
            this.column = column;
            this.leds = new WS2812Controller(pin, this.row * this.column, WS2812Controller.DataFormat.rgb565);

            Clear();
        }

        public override void Clear()
        {
            leds.Clear();
        }

        public override void SetPixel(int x, int y, uint color)
        {
            if (x < 0 || x >= this.column) return;
            if (y < 0 || y >= this.row) return;

            // odd columns are inverted
            if ((x & 0x01) != 0)
            {
                y = (int)(this.row - 1 - y);
            }

            var index = x * this.row + y;
            int b = this.Brightness;

            leds.SetColor((int)index,
                (byte)(((color >> 16) & 0xFF) * b / 255),
                (byte)(((color >> 8) & 0xFF) * b / 255),
                (byte)((color & 0xFF) * b / 255));
        }

        public void Flush()
        {
            leds.Flush();
        }

        /// <summary>Rainbow color wheel, position 0-255.</summary>
        public static uint Wheel(int position)
        {
            position &= 0xFF;
            if (position < 85)
                return ColorFromRgb((byte)(255 - position * 3), (byte)(position * 3), 0);
            if (position < 170)
            {
                position -= 85;
                return ColorFromRgb(0, (byte)(255 - position * 3), (byte)(position * 3));
            }
            position -= 170;
            return ColorFromRgb((byte)(position * 3), 0, (byte)(255 - position * 3));
        }
    }
}
