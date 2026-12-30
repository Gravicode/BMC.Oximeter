using System;

namespace BMC.Oximeter
{
    static class Clock
    {
        public static long NowMs => DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond;
    }
}
