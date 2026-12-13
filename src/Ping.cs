using System;
using System.Net.NetworkInformation;
using System.Threading;

namespace CoreGlow
{
    // Background thread: pings Host once a second. The UI only reads Latest.
    public class PingMonitor
    {
        public const string Host = "1.1.1.1";
        const int TimeoutMs = 1000, PeriodMs = 1000;

        readonly bool demo;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Thread thread;
        readonly object gate = new object();
        double? latest;                                           // ms; null = timeout / no network
        bool hasResult;
        string lastError;

        public PingMonitor(bool demo)
        {
            this.demo = demo;
            thread = new Thread(Run) { IsBackground = true, Name = "ping" };
        }

        /// Latest round trip in ms; null = no reply. has is false until the first answer.
        public double? Latest(out bool has)
        {
            lock (gate) { has = hasResult; return latest; }
        }

        public void Start() { thread.Start(); }

        public void Stop()
        {
            stop.Set();
            thread.Join(TimeoutMs + 1000);
        }

        void Publish(double? ms) { lock (gate) { latest = ms; hasResult = true; } }

        void Run()
        {
            try
            {
                using (var p = new Ping())
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    do Publish(demo ? DemoMs(sw.Elapsed.TotalSeconds) : Once(p));
                    while (!stop.WaitOne(PeriodMs));
                }
            }
            catch (Exception ex)
            {
                Log.Error("Ping thread crashed", ex);
            }
        }

        double? Once(Ping p)
        {
            string error = null;
            double? ms = null;
            try
            {
                var r = p.Send(Host, TimeoutMs);
                if (r.Status == IPStatus.Success) ms = r.RoundtripTime;
                else error = r.Status.ToString();
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
            }
            if (error != null && error != lastError) Log.Warn("Ping " + Host + ": " + error);   // once per distinct error
            lastError = error;
            return ms;
        }

        static double? DemoMs(double t)
        {
            if (Math.Sin(t / 13) > 0.97) return null;            // an occasional lost packet
            return Math.Max(1, 40 + 70 * Math.Sin(t / 8) + 8 * Math.Sin(t * 1.7));
        }
    }
}
