//=================================================================
// PsDiag.cs
// PureSignal feasibility diagnostic for the FLEX-5000A. No correction is applied
// and nothing is changed in the transmit path.
//
// OPT-IN: create ENABLE_PS_DIAG.txt next to PowerSDR.exe (or set POWERSDR_WDSP_PSDIAG=1).
//
// While you transmit, once a second it logs the peak and RMS level (dBFS, 1.0 = 0 dB,
// complex I/Q) of RX1, RX2 and the transmit I/Q, plus the RX1 antenna, loop, RX2 antenna
// and full-duplex settings. About every two seconds of transmit it also correlates the
// envelope of the transmit signal with the envelope of RX1 and logs the correlation
// (r) and the delay in samples. A high r (> 0.5) with a clear delay means RX1 is
// receiving a sample of your transmit signal. It needs a modulated signal (voice or
// two-tone), because a steady carrier has no envelope to correlate.
//
// Output goes to the Debug output and to PSDIAG.log next to PowerSDR.exe.
//
// OPTIONAL, EXPERIMENTAL: POWERSDR_WDSP_PSDIAG_TXMON=1 calls FWC.SetTXMon(true) about
// 50 ms after you key up and FWC.SetTXMon(false) when you unkey. PowerSDR itself only
// ever calls SetTXMon(false), so what the radio does with true is unverified. Use a
// DUMMY LOAD and LOW POWER, and leave it off until the plain run is understood.
//=================================================================

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace PowerSDR
{
    internal static unsafe class PsDiag
    {
        private const int Decimation = 8;      // envelope decimation
        private const int EnvPoints = 1024;    // 8192 samples per correlation
        private const int MaxLag = 256;        // +/- 256 points = +/- 2048 samples

        private static readonly bool enabled = IsEnabled();
        private static readonly bool useTxMon = false; // EnvFlag("POWERSDR_WDSP_PSDIAG_TXMON");
        internal static bool Enabled { get { return enabled; } }

        private sealed class StatSet
        {
            internal long samples;
            internal readonly double[] peak = new double[3];
            internal readonly double[] energy = new double[3];

            internal void Add(int ch, float* i, float* q, int count)
            {
                if (i == null || q == null) return;
                double pk = peak[ch], en = 0;
                for (int k = 0; k < count; k++)
                {
                    double a = i[k], b = q[k];
                    double m = Math.Max(Math.Abs(a), Math.Abs(b));
                    if (m > pk) pk = m;
                    en += a * a + b * b;
                }
                peak[ch] = pk;
                energy[ch] += en;
            }

            internal void Reset()
            {
                samples = 0;
                for (int k = 0; k < 3; k++) { peak[k] = 0; energy[k] = 0; }
            }
        }

        private static readonly StatSet txSet = new StatSet();
        private static readonly StatSet rxSet = new StatSet();
        private static bool wasTx;
        private static long windowSamples, txSamplesSinceKey, nextCaptureAt;
        private static int windowCount;
        private static long txStartTimestamp;

        // Envelope capture (audio thread only until handed to the worker).
        private static float[] envTx = new float[EnvPoints];
        private static float[] envRx = new float[EnvPoints];
        private static readonly float[] rawTxI = new float[EnvPoints * Decimation];
        private static readonly float[] rawTxQ = new float[EnvPoints * Decimation];
        private static readonly float[] rawRxI = new float[EnvPoints * Decimation];
        private static readonly float[] rawRxQ = new float[EnvPoints * Decimation];
        private static int envIndex, accCount;
        private static double accTx, accRx;
        private static bool capturing;

        // Hardware TX monitor request (worker thread applies it).
        private static readonly object hwLock = new object();
        private static volatile bool txMonWanted;
        private static bool txMonApplied;

        private static readonly object logLock = new object();

        // Call once per audio block, after the transmit I/Q (outs[2], outs[3]) is final.
        internal static void Process(float** ins, float** outs, int count, bool receiving)
        {
            if (!enabled || count <= 0 || ins == null || outs == null) return;
            try
            {
                int rate = Audio.SampleRate1;
                if (rate <= 0) rate = 48000;
                StatSet s = receiving ? rxSet : txSet;
                s.Add(0, ins[0], ins[1], count);
                s.Add(1, ins[4], ins[5], count);
                s.Add(2, outs[2], outs[3], count);
                s.samples += count;

                if (!receiving && !wasTx)
                {
                    wasTx = true;
                    txStartTimestamp = Stopwatch.GetTimestamp();
                    Log("PSDIAG: key-down. " + State());
                    txSamplesSinceKey = 0;
                    nextCaptureAt = (long)(rate * 0.3); // skip key-up transients
                    capturing = false;
                    if (useTxMon) RequestTxMon(true);
                }
                else if (receiving && wasTx)
                {
                    wasTx = false;
                    capturing = false;
                    Log("PSDIAG: key-up after " + ((Stopwatch.GetTimestamp() - txStartTimestamp) * 1000L / Stopwatch.Frequency) + " ms (" + txSamplesSinceKey + " TX samples). " + State());
                    ReportWindow(rate, true);
                    if (useTxMon) RequestTxMon(false);
                }

                if (!receiving)
                {
                    txSamplesSinceKey += count;
                    CaptureEnvelope(ins, outs, count, rate);
                }

                windowSamples += count;
                if (windowSamples >= rate) ReportWindow(rate, false);
            }
            catch (Exception ex) { Log("PSDIAG error: " + ex.Message); }
        }

        private static void CaptureEnvelope(float** ins, float** outs, int count, int rate)
        {
            if (!capturing)
            {
                if (txSamplesSinceKey < nextCaptureAt) return;
                capturing = true;
                envIndex = 0; accCount = 0; accTx = 0; accRx = 0;
            }
            float* ti = outs[2]; float* tq = outs[3];
            float* ri = ins[0]; float* rq = ins[1];
            if (ti == null || tq == null || ri == null || rq == null) return;
            for (int k = 0; k < count; k++)
            {
                int ri2 = envIndex * Decimation + accCount;
                rawTxI[ri2] = ti[k]; rawTxQ[ri2] = tq[k]; rawRxI[ri2] = ri[k]; rawRxQ[ri2] = rq[k];
                accTx += Math.Sqrt((double)ti[k] * ti[k] + (double)tq[k] * tq[k]);
                accRx += Math.Sqrt((double)ri[k] * ri[k] + (double)rq[k] * rq[k]);
                if (++accCount == Decimation)
                {
                    envTx[envIndex] = (float)(accTx / Decimation);
                    envRx[envIndex] = (float)(accRx / Decimation);
                    accCount = 0; accTx = 0; accRx = 0;
                    if (++envIndex == EnvPoints)
                    {
                        float[] a = (float[])envTx.Clone();
                        float[] b = (float[])envRx.Clone();
                        capturing = false;
                        nextCaptureAt = txSamplesSinceKey + 2L * rate; // next one in ~2 s
                        string state = State();
                        float[] ti2 = (float[])rawTxI.Clone(), tq2 = (float[])rawTxQ.Clone();
                        float[] ri3 = (float[])rawRxI.Clone(), rq3 = (float[])rawRxQ.Clone();
                        int sr = rate;
                        ThreadPool.QueueUserWorkItem(delegate(object o) { Correlate(a, b, state); Spectrum(ti2, tq2, ri3, rq3, sr, state); });
                        return;
                    }
                }
            }
        }

        private static void Correlate(float[] tx, float[] rx, string state)
        {
            try
            {
                int n = tx.Length;
                double[] x = new double[n], y = new double[n];
                double mx = 0, my = 0;
                for (int i = 0; i < n; i++) { mx += tx[i]; my += rx[i]; }
                mx /= n; my /= n;
                double vx = 0, vy = 0;
                for (int i = 0; i < n; i++)
                {
                    x[i] = tx[i] - mx; y[i] = rx[i] - my;
                    vx += x[i] * x[i]; vy += y[i] * y[i];
                }
                if (vx < 1e-12)
                { Log("PSDIAG corr: TX envelope is flat (steady carrier). Use voice or two-tone. " + state); return; }
                if (vy < 1e-18)
                { Log("PSDIAG corr: RX1 envelope is flat/silent during TX, so RX1 sees nothing of the TX. " + state); return; }

                double best = 0, sumAbs = 0, r0 = 0;
                int bestLag = 0, lags = 0;
                for (int lag = -MaxLag; lag <= MaxLag; lag++)
                {
                    double sxy = 0, sxx = 0, syy = 0;
                    int start = Math.Max(0, -lag), end = Math.Min(n, n - lag);
                    for (int i = start; i < end; i++)
                    {
                        double a = x[i], b = y[i + lag];
                        sxy += a * b; sxx += a * a; syy += b * b;
                    }
                    double d = Math.Sqrt(sxx * syy);
                    double r = d > 0 ? sxy / d : 0;
                    if (lag == 0) r0 = r;
                    sumAbs += Math.Abs(r); lags++;
                    if (Math.Abs(r) > Math.Abs(best)) { best = r; bestLag = lag; }
                }
                double avg = sumAbs / Math.Max(1, lags);
                Log("PSDIAG corr: r=" + best.ToString("F3", CultureInfo.InvariantCulture) +
                    " at lag " + (bestLag * Decimation) + " samples (RX1 " + (bestLag >= 0 ? "after" : "before") +
                    " TX), r at lag 0 = " + r0.ToString("F3", CultureInfo.InvariantCulture) +
                    ", mean |r| over all lags = " + avg.ToString("F3", CultureInfo.InvariantCulture) +
                    "  [r > 0.5 well above the mean => RX1 holds a sample of the TX; with a two-tone the envelope repeats, so the lag is only known modulo the beat period] " + state);
            }
            catch (Exception ex) { Log("PSDIAG corr error: " + ex.Message); }
        }

        // Full-band complex (I + jQ) spectrum of the transmit I/Q and of RX1 at the same
        // moment (FFT, +/- half the sample rate). Shows the strongest tones of each, where RX1
        // holds the transmit tones (same frequency? mirrored? offset?) and the gain and
        // phase at the transmit tone frequencies. PureSignal needs RX1 tuned to the
        // transmit frequency, with the tones at the same frequencies.
        private static void Spectrum(float[] ti, float[] tq, float[] ri, float[] rq, int rate, string state)
        {
            try
            {
                int n = ti.Length;
                double[] w = new double[n];
                double sw = 0;
                for (int k = 0; k < n; k++) { w[k] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (n - 1)); sw += w[k]; }
                double[] tRe = new double[n], tIm = new double[n], rRe = new double[n], rIm = new double[n];
                for (int k = 0; k < n; k++)
                {
                    tRe[k] = ti[k] * w[k]; tIm[k] = tq[k] * w[k];
                    rRe[k] = ri[k] * w[k]; rIm[k] = rq[k] * w[k];
                }
                Fft(tRe, tIm);
                Fft(rRe, rIm);
                // Shift so index j means frequency (j - n/2) * df, and normalise so a tone of
                // amplitude A reads A.
                double[] sTr = new double[n], sTi = new double[n], sRr = new double[n], sRi = new double[n];
                for (int j = 0; j < n; j++)
                {
                    int src = (j + n / 2) % n;
                    sTr[j] = tRe[src] / sw; sTi[j] = tIm[src] / sw;
                    sRr[j] = rRe[src] / sw; sRi[j] = rIm[src] / sw;
                }
                double df = (double)rate / n;
                double start = -(n / 2) * df;
                int minSep = Math.Max(2, (int)(150.0 / df));
                int[] tp = TopPeaks(sTr, sTi, 3, minSep);
                int[] rp = TopPeaks(sRr, sRi, 4, minSep);

                var sb = new System.Text.StringBuilder("PSDIAG spectrum (full band, " + df.ToString("F1", CultureInfo.InvariantCulture) + " Hz bins) | TX tones: ");
                AppendPeaks(sb, tp, sTr, sTi, start, df);
                sb.Append("| RX1 tones: ");
                AppendPeaks(sb, rp, sRr, sRi, start, df);

                if (tp.Length >= 2 && rp.Length >= 2)
                {
                    double t0 = start + tp[0] * df, t1 = start + tp[1] * df;
                    double r0 = start + rp[0] * df, r1 = start + rp[1] * df;
                    double txCentre = 0.5 * (t0 + t1), rxCentre = 0.5 * (r0 + r1);
                    sb.Append("| TX pair spacing " + Math.Abs(t0 - t1).ToString("F0", CultureInfo.InvariantCulture) +
                        " Hz, RX1 pair spacing " + Math.Abs(r0 - r1).ToString("F0", CultureInfo.InvariantCulture) +
                        " Hz | RX1 offset from TX if same sign " + (rxCentre - txCentre).ToString("F0", CultureInfo.InvariantCulture) +
                        " Hz, if mirrored " + (rxCentre + txCentre).ToString("F0", CultureInfo.InvariantCulture) + " Hz ");
                }

                sb.Append("| RX1/TX at TX tone freq: ");
                for (int i = 0; i < tp.Length; i++)
                {
                    int bi = tp[i];
                    double ta = Math.Sqrt(sTr[bi] * sTr[bi] + sTi[bi] * sTi[bi]);
                    double ra = Math.Sqrt(sRr[bi] * sRr[bi] + sRi[bi] * sRi[bi]);
                    double dph = Math.Atan2(sRi[bi], sRr[bi]) - Math.Atan2(sTi[bi], sTr[bi]);
                    while (dph > Math.PI) dph -= 2 * Math.PI;
                    while (dph < -Math.PI) dph += 2 * Math.PI;
                    sb.Append((start + bi * df).ToString("F0", CultureInfo.InvariantCulture) + "Hz: gain " +
                        Db(ra / Math.Max(ta, 1e-12)) + " dB, phase " +
                        (dph * 180.0 / Math.PI).ToString("F0", CultureInfo.InvariantCulture) + " deg; ");
                }
                sb.Append(state);
                Log(sb.ToString());
            }
            catch (Exception ex) { Log("PSDIAG spectrum error: " + ex.Message); }
        }

        // In-place radix-2 FFT (length must be a power of two).
        private static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1.0, ci = 0.0;
                    for (int k = 0; k < half; k++)
                    {
                        int p = i + k, q = i + k + half;
                        double xr = re[q] * cr - im[q] * ci;
                        double xi = re[q] * ci + im[q] * cr;
                        re[q] = re[p] - xr; im[q] = im[p] - xi;
                        re[p] += xr; im[p] += xi;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr; cr = ncr;
                    }
                }
            }
        }

        private static int[] TopPeaks(double[] re, double[] im, int count, int minSeparationBins)
        {
            int bins = re.Length;
            double[] p = new double[bins];
            for (int b = 0; b < bins; b++) p[b] = re[b] * re[b] + im[b] * im[b];
            int[] best = new int[count];
            int found = 0;
            for (int pass = 0; pass < count; pass++)
            {
                int bi = -1; double bp = 0;
                for (int b = 1; b < bins - 1; b++)
                {
                    if (p[b] <= bp || p[b] < p[b - 1] || p[b] < p[b + 1]) continue;
                    bool ok = true;
                    for (int j = 0; j < found; j++) if (Math.Abs(b - best[j]) < minSeparationBins) { ok = false; break; }
                    if (ok) { bp = p[b]; bi = b; }
                }
                if (bi < 0) break;
                best[found++] = bi;
            }
            int[] result = new int[found];
            Array.Copy(best, result, found);
            return result;
        }

        private static void AppendPeaks(System.Text.StringBuilder sb, int[] peaks, double[] re, double[] im, double startHz, double stepHz)
        {
            for (int i = 0; i < peaks.Length; i++)
            {
                int bn = peaks[i];
                double amp = Math.Sqrt(re[bn] * re[bn] + im[bn] * im[bn]);
                sb.Append((startHz + bn * stepHz).ToString("F0", CultureInfo.InvariantCulture) + "Hz " + Db(amp) + "dBFS ");
            }
        }

        private static void ReportWindow(int rate, bool force)
        {
            windowSamples = 0;
            windowCount++;
            if (txSet.samples > 0)
            {
                Log(Line("TX", txSet));
                txSet.Reset();
            }
            if (rxSet.samples > 0)
            {
                if (windowCount % 5 == 0 || force) Log(Line("RX baseline", rxSet));
                rxSet.Reset();
            }
        }

        private static string Line(string tag, StatSet s)
        {
            double n = Math.Max(1, s.samples);
            return "PSDIAG " + tag + " | RX1 pk " + Db(s.peak[0]) + " rms " + Db(Math.Sqrt(s.energy[0] / n)) +
                " | RX2 pk " + Db(s.peak[1]) + " rms " + Db(Math.Sqrt(s.energy[1] / n)) +
                " | TXout pk " + Db(s.peak[2]) + " rms " + Db(Math.Sqrt(s.energy[2] / n)) +
                " dBFS | " + State();
        }

        private static string State()
        {
            try
            {
                var c = Audio.console;
                if (c == null) return "console n/a";
                string osc = "n/a";
                try { osc = c.dsp.GetDSPRX(0, 0).RXOsc.ToString("F0", CultureInfo.InvariantCulture); } catch { }
                return "rx1_ant=" + c.RX1Ant + " rx1_loop=" + c.RX1Loop + " rx2_ant=" + c.RX2Ant +
                    " fullduplex=" + c.FullDuplex + " txmon_requested=" + txMonWanted +
                    " | rx1_rxosc_hz=" + osc + " ctunif=" + PowerSDR.Console.CTUNIF + " ctun1_hz=" + PowerSDR.Console.CTUN1_HZ;
            }
            catch (Exception ex) { return "state error: " + ex.Message; }
        }

        private static string Db(double lin)
        {
            if (!(lin > 1e-9)) return "-inf";
            return (20.0 * Math.Log10(lin)).ToString("F1", CultureInfo.InvariantCulture);
        }

        private static void RequestTxMon(bool on)
        {
            txMonWanted = on;
            ThreadPool.QueueUserWorkItem(delegate(object o)
            {
                try
                {
                    if (on) Thread.Sleep(50);
                    lock (hwLock)
                    {
                        bool want = txMonWanted;
                        if (want != txMonApplied)
                        {
                            FWC.SetTXMon(want);
                            txMonApplied = want;
                            Log("PSDIAG: FWC.SetTXMon(" + want + ")");
                        }
                    }
                }
                catch (Exception ex) { Log("PSDIAG: SetTXMon failed: " + ex.Message); }
            });
        }

        private static void Log(string text)
        {
            Debug.WriteLine(text);
            string line = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + "\r\n";
            ThreadPool.QueueUserWorkItem(delegate(object o)
            {
                try
                {
                    lock (logLock)
                        File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PSDIAG.log"), line);
                }
                catch { }
            });
        }

        private static bool EnvFlag(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEnabled()
        {
            if (EnvFlag("POWERSDR_WDSP_PSDIAG")) return true;
            return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ENABLE_PS_DIAG.txt"));
        }
    }
}
