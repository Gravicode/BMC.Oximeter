using BMC.Oximeter.Properties;
using GHIElectronics.TinyCLR.Devices.Gpio;
using GHIElectronics.TinyCLR.Devices.Spi;
using GHIElectronics.TinyCLR.Drivers.Sitronix.ST7735;
using GHIElectronics.TinyCLR.Pins;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

namespace BMC.Oximeter
{
    class Program
    {
        private const int LcdFrameMs = 100;   // ~10 fps, a full-screen SPI flush is the bottleneck
        private const int MatrixFrameMs = 50; // ~20 fps
        private const int StatusLogMs = 5000;

        private static ST7735Controller st7735;
        private static VitalSignsMonitor monitor;
        private static MatrixUi matrixUi;
        private static int matrixFrames;

        private static void Main()
        {
            Debug.WriteLine("[boot] start");
            var spi = SpiController.FromName(SC20100.SpiBus.Spi3);
            var gpio = GpioController.GetDefault();

            st7735 = new ST7735Controller(
                spi.GetDevice(ST7735Controller.GetConnectionSettings
                (SpiChipSelectType.Gpio, gpio.OpenPin(SC20100.GpioPin.PD10))), //CS pin.
                gpio.OpenPin(SC20100.GpioPin.PC4), //RS pin.
                gpio.OpenPin(SC20100.GpioPin.PE15) //RESET pin.
            );

            var backlight = gpio.OpenPin(SC20100.GpioPin.PE5);
            backlight.SetDriveMode(GpioPinDriveMode.Output);
            backlight.Write(GpioPinValue.High);

            st7735.SetDataAccessControl(true, true, false, false); //Rotate the screen.
            st7735.SetDrawWindow(0, 0, LcdUi.Width - 1, LcdUi.Height - 1);
            st7735.Enable();

            Graphics.OnFlushEvent += Graphics_OnFlushEvent;
            var screenLcd = Graphics.FromImage(new Bitmap(LcdUi.Width, LcdUi.Height));
            var lcdUi = new LcdUi(screenLcd, Resources.GetFont(Resources.FontResources.NinaB));
            Debug.WriteLine("[boot] lcd ready");

            var pin3 = gpio.OpenPin(SC20100.GpioPin.PA1);
            pin3.SetDriveMode(GpioPinDriveMode.Output);
            pin3.Write(GpioPinValue.High);

            var pin4 = gpio.OpenPin(SC20100.GpioPin.PA2);
            pin4.SetDriveMode(GpioPinDriveMode.Output);
            pin4.Write(GpioPinValue.High);

            // Start the sensor before the splash so it is already streaming when the UI starts
            var oxi = new PulseOximeter(SC20100.UartPort.Uart3);
            monitor = new VitalSignsMonitor(oxi);
            Debug.WriteLine("[boot] oximeter started");

            var matrix = new LedMatrix(gpio.OpenPin(SC20100.GpioPin.PA8), MatrixUi.Cols, MatrixUi.Rows);
            matrixUi = new MatrixUi(matrix);
            new Thread(MatrixLoop).Start();
            Debug.WriteLine("[boot] matrix started");

            lcdUi.ShowSplash();
            Debug.WriteLine("[boot] splash done, entering main loop");

            var statusLed = gpio.OpenPin(SC20100.GpioPin.PE11);
            statusLed.SetDriveMode(GpioPinDriveMode.Output);

            var snapshot = new VitalSnapshot();
            var pleth = new int[VitalSignsMonitor.PlethLength];
            int lastBeatCount = 0;
            long beatAt = 0;
            long nextFrame = Clock.NowMs;
            long nextStatus = nextFrame + StatusLogMs;
            int lcdFrames = 0;

            while (true)
            {
                long now = Clock.NowMs;

                monitor.GetSnapshot(snapshot);
                int plethHead = monitor.CopyPleth(pleth);
                lcdUi.Render(snapshot, pleth, plethHead, now);
                lcdFrames++;

                if (now >= nextStatus)
                {
                    Debug.WriteLine("[status] lcd " + (lcdFrames * 1000 / StatusLogMs) + " fps, matrix " + (matrixFrames * 1000 / StatusLogMs) +
                        " fps, state " + StateName(snapshot.State) + ", signal " + snapshot.SignalStrength + ", spo2 " + snapshot.SpO2 + ", bpm " + snapshot.PulseRate);
                    lcdFrames = 0;
                    matrixFrames = 0;
                    nextStatus = now + StatusLogMs;
                }

                // Status LED: flash on every heartbeat, short blip once a second otherwise
                if (snapshot.BeatCount != lastBeatCount)
                {
                    lastBeatCount = snapshot.BeatCount;
                    beatAt = now;
                }
                bool measuring = snapshot.State == MonitorState.Measuring || snapshot.State == MonitorState.Ready;
                bool ledOn = measuring ? now - beatAt < LcdFrameMs : now % 1000 < LcdFrameMs;
                statusLed.Write(ledOn ? GpioPinValue.High : GpioPinValue.Low);

                nextFrame += LcdFrameMs;
                long wait = nextFrame - Clock.NowMs;
                if (wait > 0)
                    Thread.Sleep((int)wait);
                else
                    nextFrame = Clock.NowMs; // running behind, don't try to catch up
            }
        }

        private static void MatrixLoop()
        {
            var snapshot = new VitalSnapshot();
            long nextFrame = Clock.NowMs;
            while (true)
            {
                monitor.GetSnapshot(snapshot);
                matrixUi.Render(snapshot, Clock.NowMs);
                matrixFrames++;

                // Rendering + WS2812 flush take a large part of the frame, so sleep only for the remainder
                nextFrame += MatrixFrameMs;
                long wait = nextFrame - Clock.NowMs;
                if (wait > 0)
                    Thread.Sleep((int)wait);
                else
                    nextFrame = Clock.NowMs;
            }
        }

        private static string StateName(MonitorState state)
        {
            switch (state)
            {
                case MonitorState.NoSensor: return "NoSensor";
                case MonitorState.Idle: return "Idle";
                case MonitorState.Measuring: return "Measuring";
                default: return "Ready";
            }
        }

        private static void Graphics_OnFlushEvent(Graphics sender, byte[] data, int x, int y, int width, int height, int originalWidth)
        {
            try
            {
                st7735.DrawBuffer(data);
            }
            catch (Exception)
            {
            }
        }
    }
}
