//=================================================================
// WdspTransmitter.cs
// Experimental WDSP TXA transmit path (stage 1: TX only, no PureSignal).
//
// OPT-IN. Nothing changes unless you create a file named
// ENABLE_WDSP_TX.txt next to PowerSDR.exe (or set POWERSDR_WDSP_TX=1).
// Create DISABLE_WDSP_TX.txt (or POWERSDR_WDSP_TX=0) to force DttSP TX.
// Requires the WDSP RX backend to be active (same wdsp.dll, version >= 2.11).
//
// Design: DttSP still runs every block (so its state and meters stay
// valid). When transmitting in a supported mode, the WDSP TXA output
// overwrites the DttSP transmit I/Q pair. On ANY failure the DttSP
// output is left untouched, so TX falls back to the legacy path.
//
// First on-air test: DUMMY LOAD, LOW DRIVE. See the TX_SWAP_IQ and
// TX_GAIN notes below - the sideband sense and the output scale could
// not be verified without the radio.
//=================================================================

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PowerSDR
{
    internal static unsafe class WdspTxNative
    {
        private const string DllName = "wdsp.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetChannelState(int channel, int state, int dmode);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAMode(int channel, int mode);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXABandpassFreqs(int channel, double low, double high);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXABandpassRun(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAPanelRun(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAPanelSelect(int channel, int select);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAPanelGain1(int channel, double gain);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAEQRun(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAGrphEQ(int channel, int* values);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAGrphEQ10(int channel, int* values);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXALevelerSt(int channel, int state);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXALevelerTop(int channel, double maxgain);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXALevelerAttack(int channel, int attack);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXALevelerDecay(int channel, int decay);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXALevelerHang(int channel, int hang);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAALCSt(int channel, int state);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAALCAttack(int channel, int attack);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAALCDecay(int channel, int decay);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAALCHang(int channel, int hang);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXACompressorRun(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXACompressorGain(int channel, double gain);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAAMCarrierLevel(int channel, double level);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXAFMDeviation(int channel, double deviation);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXACTCSSRun(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetTXACTCSSFreq(int channel, double freq);
    }

    internal sealed unsafe class WdspTransmitter
    {
        // RX uses WDSP channels 0, 1 and 2. TX takes channel 3.
        internal const int TxChannel = 3;
        private const int MinimumWdspVersion = 211;

        // ---- Bring-up knobs (environment variables, read once) -------------
        // POWERSDR_WDSP_TX_SWAP=1  swap I and Q on output. If USB comes out as
        //                          LSB (or vice versa) on the first test, set this.
        // POWERSDR_WDSP_TX_GAIN=x  linear output scale (default 1.0). Compare the
        //                          dummy-load power with the same drive in DttSP
        //                          mode and adjust; start low.
        private static readonly bool swapIq = EnvFlag("POWERSDR_WDSP_TX_SWAP");
        private static readonly double outputGain = EnvDouble("POWERSDR_WDSP_TX_GAIN", 1.0);
        // POWERSDR_WDSP_TX_AMCARRIER=x (0..1) overrides the AM carrier level sent to
        // WDSP. PowerSDR's value (default 0.35) is a DttSP amplitude; WDSP's modulator
        // uses a different scale, so AM may need its own value (try 0.5).
        private static readonly double amCarrierOverride = EnvRange("POWERSDR_WDSP_TX_AMCARRIER", -1.0);
        // Measured on a FLEX-5000A: a +11.025 kHz rotation put the AM carrier 22 kHz low,
        // so the default shift is negative. POWERSDR_WDSP_TX_SHIFT_REVERSE=1 flips it back.
        private static readonly bool shiftReverse = EnvFlag("POWERSDR_WDSP_TX_SHIFT_REVERSE");
        // Start value: the PureSignal tab's "Use WDSP for transmit" tick box (saved in the Setup database) sets it
        // through SetRequested(). The old ENABLE_WDSP_TX.txt / POWERSDR_WDSP_TX still work as a start value.
        private static volatile bool requested = IsRequested();
        internal static bool Requested { get { return requested; } }
        internal static void SetRequested(bool on) { requested = on; }
        internal bool IsRunning { get { return running && !disabled; } }

        private readonly object channelLock = new object();
        private bool channelOpen, disabled, running, settingsApplied;
        private int blockSize, sampleRate;
        private IntPtr scratchI = IntPtr.Zero, scratchQ = IntPtr.Zero;

        private DSPMode appliedMode;
        private int appliedLow, appliedHigh;
        private int appliedEqBands = -1;
        private bool appliedEqOn;
        private readonly int[] appliedEq10 = new int[11];
        private readonly int[] appliedEq3 = new int[4];
        private bool appliedLevelerOn;
        private double appliedLevelerTop = Double.NaN;
        private int appliedLevelerAttack = -1, appliedLevelerDecay = -1, appliedLevelerHang = -1;
        private int appliedAlcAttack = -1, appliedAlcDecay = -1, appliedAlcHang = -1;
        private bool appliedCompOn;
        private double appliedCompLevel = Double.NaN;
        private double appliedAmCarrier = Double.NaN;
        private double appliedFmDeviation = Double.NaN;
        private bool appliedCtcssOn;
        private double appliedCtcssFreq = Double.NaN;
        private bool warnedEq;
        private double shiftPr = 1.0, shiftPq = 0.0; // continuous shift phasor
        private float txPeakPre;                      // peak before the +/-1.0 safety clamp
        private long txClipped, txSamplesTotal;        // samples the clamp had to limit

        // Modes where this stage deliberately leaves the DttSP / CW-synth
        // output alone (CW keying and non-voice modes are not ported yet).
        private static bool Supported(DSPMode m)
        {
            switch (m)
            {
                case DSPMode.LSB:
                case DSPMode.USB:
                case DSPMode.DSB:
                case DSPMode.AM:
                case DSPMode.FM:
                case DSPMode.DIGU:
                case DSPMode.DIGL:
                case DSPMode.SAM: // transmits as AM
                    return true;
                default:
                    return false;
            }
        }

        // Called before the stream starts (like WdspReceiver.Prepare) so
        // FFT planning never happens inside the real-time callback.
        internal void Prepare(DSPTX tx, int sampleCount, int rate)
        {
            if (!requested || disabled || tx == null || sampleCount <= 0 || rate <= 0) return;
            try
            {
                EnsureChannel(sampleCount, rate);
                ApplySettings(tx);
            }
            catch (Exception ex) { DisableAfterFailure(ex); }
        }

        // Returns true only if outI/outQ now hold the WDSP transmit signal.
        // On false the caller's (DttSP) output is untouched.
        internal bool Process(DSPTX tx, float* mic, float* outI, float* outQ, int count)
        {
            if (!requested || disabled || tx == null || mic == null || outI == null ||
                outQ == null || count <= 0) return false;
            if (!Supported(tx.CurrentDSPMode)) return false;
            try
            {
                EnsureChannel(count, Audio.SampleRate1);
                ApplySettings(tx);
                if (!running)
                {
                    WdspTxNative.SetChannelState(TxChannel, 1, 0);
                    running = true;
                    shiftPr = 1.0; shiftPq = 0.0;
                    txPeakPre = 0; txClipped = 0; txSamplesTotal = 0;
                    Debug.WriteLine("WDSP TX ACTIVE: mode=" + tx.CurrentDSPMode + " filter=" + appliedLow + "," + appliedHigh + " amCarrier=" + appliedAmCarrier + " txOsc=" + tx.TXOsc + " shiftHz=" + TxShiftHz(tx) + " rate=" + sampleRate + " swapIQ=" + swapIq + " gain=" + outputGain);
                }

                int error = 0;
                // Mono microphone (left) drives both I and Q; panel select = I.
                WdspNative.fexchange2(TxChannel, mic, mic,
                    (float*)scratchI, (float*)scratchQ, &error);
                // -2: non-blocking output queue momentarily empty; fexchange2 has
                // already zeroed the scratch buffers, so we send silence for that
                // block rather than mixing in an unrelated DttSP block.
                if (error != 0 && error != -2) return false;

                float* si = (float*)scratchI;
                float* sq = (float*)scratchQ;
                float g = (float)outputGain;
                txSamplesTotal += count;
                if (swapIq) { float* t = si; si = sq; sq = t; }
                // PowerSDR lowers the radio's TX frequency by 11.025 kHz in AM/SAM/FM
                // (console.cs) and DttSP places the signal 11.025 kHz up to compensate.
                // WDSP has no knowledge of that, so rotate its output by the same amount.
                double shift = TxShiftHz(tx);
                double cr = 1.0, ci = 0.0;
                if (shift != 0.0)
                {
                    double w = 2.0 * Math.PI * shift / sampleRate;
                    cr = Math.Cos(w); ci = Math.Sin(w);
                }
                double pr = shiftPr, pq = shiftPq;
                for (int i = 0; i < count; i++)
                {
                    float a = si[i] * g, b = sq[i] * g;
                    if (shift != 0.0)
                    {
                        float ra = (float)(a * pr - b * pq);
                        float rb = (float)(a * pq + b * pr);
                        a = ra; b = rb;
                        double npr = pr * cr - pq * ci;
                        pq = pr * ci + pq * cr; pr = npr;
                    }
                    float pa = Math.Abs(a), pb = Math.Abs(b);
                    if (pa > txPeakPre) txPeakPre = pa;
                    if (pb > txPeakPre) txPeakPre = pb;
                    if (pa > 1.0f || pb > 1.0f) txClipped++;
                    // Hard safety clamp: never hand the radio more than full scale.
                    if (!(a <= 1.0f)) a = (a > 1.0f) ? 1.0f : 0.0f; // also catches NaN
                    if (!(a >= -1.0f)) a = (a < -1.0f) ? -1.0f : 0.0f;
                    if (!(b <= 1.0f)) b = (b > 1.0f) ? 1.0f : 0.0f;
                    if (!(b >= -1.0f)) b = (b < -1.0f) ? -1.0f : 0.0f;
                    outI[i] = a;
                    outQ[i] = b;
                }
                double mag = Math.Sqrt(pr * pr + pq * pq);
                if (mag > 0.0) { pr /= mag; pq /= mag; }
                shiftPr = pr; shiftPq = pq;
                return true;
            }
            catch (Exception ex)
            {
                DisableAfterFailure(ex);
                return false;
            }
        }

        // First receive block after a transmission: stop the TX channel so
        // it starts clean (with its own slew-up ramp) on the next MOX.
        internal void EndTransmit()
        {
            if (!running) return;
            running = false;
            Debug.WriteLine("WDSP TX stopped (back to receive). Peak before clamp = " + txPeakPre.ToString("F3") +
                " (" + (txPeakPre > 0 ? (20.0 * Math.Log10(txPeakPre)).ToString("F1") : "-inf") + " dBFS), clamp limited " +
                txClipped + " of " + txSamplesTotal + " samples");
            try { if (channelOpen) WdspTxNative.SetChannelState(TxChannel, 0, 0); }
            catch (Exception ex) { DisableAfterFailure(ex); }
        }

        internal void Close()
        {
            lock (channelLock)
            {
                try { if (channelOpen) WdspNative.CloseChannel(TxChannel); } catch { }
                channelOpen = false; running = false;
                FreeScratch();
            }
        }

        private void EnsureChannel(int count, int rate)
        {
            if (channelOpen && blockSize == count && sampleRate == rate) return;
            lock (channelLock)
            {
                if (channelOpen && blockSize == count && sampleRate == rate) return;
                if (channelOpen) WdspNative.CloseChannel(TxChannel);
                channelOpen = false; running = false;
                FreeScratch();

                int version = WdspNative.GetWDSPVersion();
                if (version < MinimumWdspVersion)
                    throw new InvalidOperationException("WDSP version " + version + " is too old.");

                scratchI = Marshal.AllocHGlobal(count * sizeof(float));
                scratchQ = Marshal.AllocHGlobal(count * sizeof(float));
                // 96 kHz DSP rate for 48/96 kHz streams, 192 kHz stays at 192 kHz.
                int dspRate = rate >= 192000 ? 192000 : 96000;
                int dspSize = (int)Math.Max(2048L, (long)count * dspRate / rate);
                // type 1 = TX channel; opened inactive (state 0) and switched
                // on at the first transmit block. Up/down slews ramp the key.
                WdspNative.OpenChannel(TxChannel, count, dspSize, rate, dspRate, rate,
                    1, 0, 0.010, 0.025, 0.0, 0.010, 0);

                blockSize = count; sampleRate = rate;
                channelOpen = true; settingsApplied = false;
                appliedEqBands = -1;
                Debug.WriteLine("WDSP TX channel " + TxChannel + " open. Version=" + version +
                    " Rate=" + rate + " DspRate=" + dspRate + " Block=" + count);
            }
        }

        private void ApplySettings(DSPTX tx)
        {
            int ch = TxChannel;
            bool first = !settingsApplied;
            if (first)
            {
                WdspTxNative.SetTXAPanelSelect(ch, 2); // use I (mic is mono)
                WdspTxNative.SetTXAPanelGain1(ch, 1.0);
                WdspTxNative.SetTXAPanelRun(ch, 1);
                WdspTxNative.SetTXABandpassRun(ch, 1);
                WdspTxNative.SetTXAALCSt(ch, 1);
                settingsApplied = true;
            }

            DSPMode mode = tx.CurrentDSPMode;
            if (first || mode != appliedMode)
            {
                // DSPMode order equals WDSP txaMode order (LSB, USB, DSB, CWL, CWU,
                // FM, AM, DIGU, SPEC, DIGL, SAM, DRM). SAM transmits as AM.
                int m = (int)mode;
                if (mode == DSPMode.SAM) m = (int)DSPMode.AM;
                WdspTxNative.SetTXAMode(ch, m);
                appliedMode = mode;
            }

            int lo = tx.TXFilterLow, hi = tx.TXFilterHigh;
            if (first || lo != appliedLow || hi != appliedHigh)
            {
                WdspTxNative.SetTXABandpassFreqs(ch, lo, hi);
                appliedLow = lo; appliedHigh = hi;
            }

            ApplyEqualizer(tx, first);

            bool lvOn = tx.TXLevelerOn;
            if (first || lvOn != appliedLevelerOn)
            { WdspTxNative.SetTXALevelerSt(ch, lvOn ? 1 : 0); appliedLevelerOn = lvOn; }
            double lvTop = tx.TXLevelerMaxGain;
            if (first || lvTop != appliedLevelerTop)
            { WdspTxNative.SetTXALevelerTop(ch, lvTop); appliedLevelerTop = lvTop; }
            int v = tx.TXLevelerAttack;
            if (first || v != appliedLevelerAttack) { WdspTxNative.SetTXALevelerAttack(ch, v); appliedLevelerAttack = v; }
            v = tx.TXLevelerDecay;
            if (first || v != appliedLevelerDecay) { WdspTxNative.SetTXALevelerDecay(ch, v); appliedLevelerDecay = v; }
            v = tx.TXLevelerHang;
            if (first || v != appliedLevelerHang) { WdspTxNative.SetTXALevelerHang(ch, v); appliedLevelerHang = v; }

            v = tx.TXALCAttack;
            if (first || v != appliedAlcAttack) { WdspTxNative.SetTXAALCAttack(ch, v); appliedAlcAttack = v; }
            v = tx.TXALCDecay;
            if (first || v != appliedAlcDecay) { WdspTxNative.SetTXAALCDecay(ch, v); appliedAlcDecay = v; }
            v = tx.TXALCHang;
            if (first || v != appliedAlcHang) { WdspTxNative.SetTXAALCHang(ch, v); appliedAlcHang = v; }

            bool cpOn = tx.TXCompandOn;
            if (first || cpOn != appliedCompOn)
            { WdspTxNative.SetTXACompressorRun(ch, cpOn ? 1 : 0); appliedCompOn = cpOn; }
            double cpLevel = tx.TXCompandLevel;
            if (first || cpLevel != appliedCompLevel)
            { WdspTxNative.SetTXACompressorGain(ch, cpLevel); appliedCompLevel = cpLevel; }

            double amc = amCarrierOverride >= 0 ? amCarrierOverride : tx.TXAMCarrierLevel;
            if (first || amc != appliedAmCarrier)
            {
                WdspTxNative.SetTXAAMCarrierLevel(ch, amc); appliedAmCarrier = amc;
                Debug.WriteLine("WDSP TX AM carrier level = " + amc + (amCarrierOverride >= 0 ? " (override)" : " (from PowerSDR)"));
            }
            double dev = tx.TXFMDeviation;
            if (first || dev != appliedFmDeviation)
            { WdspTxNative.SetTXAFMDeviation(ch, dev); appliedFmDeviation = dev; }
            bool ct = tx.CTCSSFlag;
            if (first || ct != appliedCtcssOn)
            { WdspTxNative.SetTXACTCSSRun(ch, ct ? 1 : 0); appliedCtcssOn = ct; }
            double cf = tx.CTCSSFreqHz;
            if (first || cf != appliedCtcssFreq)
            { WdspTxNative.SetTXACTCSSFreq(ch, cf); appliedCtcssFreq = cf; }
        }

        // 3-band and 10-band graphic EQ map directly. The 28-band, 9-band PEQ
        // and 37-band modes are not ported in stage 1: the EQ is bypassed for
        // them (logged once) instead of guessing a curve.
        private void ApplyEqualizer(DSPTX tx, bool first)
        {
            int ch = TxChannel;
            int bands = tx.TXEQNumBands;
            bool on = tx.TXEQOn;
            bool supported = bands == 3 || bands == 10;
            if (!supported && on && !warnedEq)
            {
                warnedEq = true;
                Debug.WriteLine("WDSP TX: " + bands + "-band TX EQ not ported yet; EQ bypassed.");
            }

            bool changed = first || bands != appliedEqBands;
            if (supported)
            {
                int[] src = bands == 3 ? tx.TXEQ3 : tx.TXEQ10;
                int[] dst = bands == 3 ? appliedEq3 : appliedEq10;
                if (src != null)
                {
                    for (int i = 0; i < dst.Length && i < src.Length; i++)
                        if (dst[i] != src[i]) { dst[i] = src[i]; changed = true; }
                }
                if (changed)
                {
                    fixed (int* p = dst)
                    {
                        if (bands == 3) WdspTxNative.SetTXAGrphEQ(ch, p);
                        else WdspTxNative.SetTXAGrphEQ10(ch, p);
                    }
                }
            }
            bool run = supported && on;
            if (changed || run != appliedEqOn)
            {
                WdspTxNative.SetTXAEQRun(ch, run ? 1 : 0);
                appliedEqOn = run;
            }
            appliedEqBands = bands;
        }

        private void DisableAfterFailure(Exception ex)
        {
            disabled = true;
            running = false;
            Debug.WriteLine("WDSP TX disabled, DttSP TX in use: " + ex);
            try { lock (channelLock) { if (channelOpen) WdspNative.CloseChannel(TxChannel); channelOpen = false; FreeScratch(); } }
            catch { }
        }

        private void FreeScratch()
        {
            if (scratchI != IntPtr.Zero) { Marshal.FreeHGlobal(scratchI); scratchI = IntPtr.Zero; }
            if (scratchQ != IntPtr.Zero) { Marshal.FreeHGlobal(scratchQ); scratchQ = IntPtr.Zero; }
        }

        private static bool EnvFlag(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static double EnvDouble(string name, double fallback)
        {
            double d;
            string v = Environment.GetEnvironmentVariable(name);
            if (v != null && Double.TryParse(v, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out d) && d > 0 && d <= 4.0) return d;
            return fallback;
        }

        // Same offsets PowerSDR applies for DttSP: FM sets TXOsc = 11025; AM and SAM
        // lower the radio frequency by 11.025 kHz without setting TXOsc; DSB/SSB use none.
        private static double TxShiftHz(DSPTX tx)
        {
            double f = tx.TXOsc;
            if (f == 0.0)
            {
                DSPMode m = tx.CurrentDSPMode;
                if (m == DSPMode.AM || m == DSPMode.SAM) f = 11025.0;
            }
            return shiftReverse ? f : -f;
        }

        private static double EnvRange(string name, double fallback)
        {
            double d;
            string v = Environment.GetEnvironmentVariable(name);
            if (v != null && Double.TryParse(v, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out d) && d >= 0 && d <= 1.0) return d;
            return fallback;
        }

        private static bool IsRequested()
        {
            string value = Environment.GetEnvironmentVariable("POWERSDR_WDSP_TX");
            if (value == "0" || String.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) return false;
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            if (File.Exists(Path.Combine(dir, "DISABLE_WDSP_TX.txt"))) return false;
            if (value == "1" || String.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) return true;
            return File.Exists(Path.Combine(dir, "ENABLE_WDSP_TX.txt"));
        }
    }
}
