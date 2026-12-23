//=================================================================
// PureSignal.cs
// Experimental PureSignal (adaptive TX predistortion) for the FLEX-5000A,
// driving the PS engine that is already inside wdsp.dll (calcc / pscc).
//
// OPT-IN. Nothing changes unless you create ENABLE_PS.txt next to
// PowerSDR.exe (or set POWERSDR_WDSP_PS=1). It also needs the WDSP TX
// path (ENABLE_WDSP_TX.txt) and FULL DUPLEX ON (red button), because the
// feedback is RX1's raw I/Q while transmitting.
//
// What it does each transmitted block:
//   1. Takes the final TX I/Q (outs[2], outs[3]) and RX1's raw I/Q
//      (ins[0], ins[1]) - the same pairs PsDiag measured.
//   2. Rotates RX1 by -RXOsc (the DDS IF, normally -9000 Hz) so its tones sit
//      at the same baseband frequency as the transmit tones.
//   3. Delays TX by the measured TX->RX1 loop delay (found automatically at the
//      start of each transmission by FFT cross-correlation) so both are
//      sample-aligned.
//   4. Calls pscc(channel, size, tx, rx). WDSP computes the correction and
//      applies it inside the TX channel (the iqc stage) by itself.
//
// SAFETY GATES (PS stays idle, with a Debug line saying why, unless):
//   - WDSP TX is active and the mode is LSB/USB/DSB/DIGL/DIGU (no AM/FM shift)
//   - full duplex is on and RX1 really holds a copy of the TX
//     (normalised complex correlation >= 0.7 after alignment)
//   - the feedback peak is between about -45 and -6 dBFS
// Any exception disables PureSignal for the session; TX continues without it.
//
// FIRST TEST: DUMMY LOAD, LOW DRIVE (drive 4 / two-tone level 2 gave
// RX1 peak -25 dBFS on your radio), a clean steady two-tone or voice.
// Environment / file knobs (all optional):
//   POWERSDR_WDSP_PS=1                 (or ENABLE_PS.txt)
//   POWERSDR_WDSP_PS_MODE=single       one calibration then hold (default: auto)
//   POWERSDR_WDSP_PS_HWPEAK=x          TX amplitude at which the amplifier saturates (default 1.0 = full scale)
//   POWERSDR_WDSP_PS_TXDELAY_NS=x      amplifier delay passed to WDSP (default 0)
//   POWERSDR_WDSP_PS_DELAY=n           force the TX->RX1 delay in samples (skips estimation)
//   POWERSDR_WDSP_PS_RESTORE=1         restore the saved correction at key-down
//   POWERSDR_WDSP_PS_TESTDIST=k        TEST ONLY: simulate amplifier compression (0.1..0.4) in the feedback copy
//                                      handed to PS, to prove the engine reduces IM3. No effect on the real TX.
//   POWERSDR_WDSP_PS_CTRL=0|1|2|3      start-up sequence: 1,2,3 as logged; 0 = rotate on each key-down. Default 2.
//   POWERSDR_WDSP_PS_ROT=hz            force the feedback rotation (default: -RXOsc)
// Output: Debug lines starting "PS:" and PureSignal.log next to the exe.
//
// Compile risk: nothing here was compiled by the author.
//=================================================================

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace PowerSDR
{
    internal static unsafe class PsNative
    {
        private const string DllName = "wdsp.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void pscc(int channel, int size, double* tx, double* rx);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSControl(int channel, int reset, int mancal, int automode, int turnon);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSMox(int channel, int mox);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSFeedbackRate(int channel, int rate);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSHWPeak(int channel, double peak);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSMoxDelay(int channel, double delay);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSLoopDelay(int channel, double delay);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern double SetPSTXDelay(int channel, double delay);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSAutomode(int channel, int automode);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSMancal(int channel, int mancal);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSReset(int channel, int reset);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSTurnon(int channel, int turnon);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void GetPSInfo(int channel, int* info);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void GetPSDisp(int channel, double* x, double* ym, double* yc, double* ys, double* xm_cor, double* ym_cor, double* xa_cor, double* ya_cor, int* nsamps_out, int* cpts_out, double* phs_ref_deg_out);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SetPSRunCal(int channel, int run);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void GetPSMaxTX(int channel, double* maxtx);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void GetPSHWPeak(int channel, double* peak);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern void PSSaveCorr(int channel, [MarshalAs(UnmanagedType.LPStr)] string filename);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern void PSRestoreCorr(int channel, [MarshalAs(UnmanagedType.LPStr)] string filename);
    }

    internal static unsafe class PureSignal
    {
        // ---- Settings for Setup (all static, take effect at the next key-down) ----
        // Start value comes from ENABLE_PS.txt / POWERSDR_WDSP_PS, so the old way still works.
        private static bool enabled = IsEnabled();
        /// <summary>Master ON/OFF. Turning it back on also clears an earlier automatic shutdown.</summary>
        public static bool On
        {
            get { return enabled; }
            set { enabled = value; if (value) failed = false; }
        }
        /// <summary>True when PS shut itself off after an error (see PureSignal.log).</summary>
        public static bool Faulted { get { return failed; } }
        /// <summary>false = keep calibrating continuously (default); true = one calibration, then hold.</summary>
        public static bool SingleCal { get { return singleCal; } set { singleCal = value; } }
        /// <summary>Reload the correction saved for this frequency at key-down.</summary>
        public static bool RestoreCorrection { get { return restoreCorr; } set { restoreCorr = value; } }
        /// <summary>0 = automatic (1.0 = full TX scale); otherwise the TX amplitude at which the amplifier saturates, 0.2..1.0.</summary>
        public static double HwPeakManual
        {
            get { return forcedHwPeak > 0 ? forcedHwPeak : 0.0; }
            set { forcedHwPeak = value > 0 ? value : -1.0; }
        }
        /// <summary>Amplifier delay in nanoseconds passed to WDSP (default 0).</summary>
        public static double AmpDelayNs { get { return txDelayNs; } set { txDelayNs = value; } }
        /// <summary>-1 = measure the TX to RX1 delay automatically; otherwise a fixed delay in samples.</summary>
        public static int DelayManualSamples { get { return forcedDelay; } set { forcedDelay = value < 0 ? -1 : value; } }
        /// <summary>0 = rotate sequences 1,2,3 on each key-down (testing); 1..4 = fixed. Default 2. 4 = keep calibrating, never "hold".</summary>
        public static int StartSequence { get { return ctrlForced; } set { ctrlForced = (value < 0 || value > 6) ? 2 : value; } }
        private static volatile string status = "PureSignal off";
        /// <summary>One-line state for the Setup page.</summary>
        public static string Status { get { return enabled ? (failed ? "PureSignal DISABLED after an error - see PureSignal.log" : status) : "PureSignal off"; } }
        internal static bool Enabled { get { return enabled && !failed; } }
        /// <summary>Copy of the console MON button, refreshed from the UI thread (the audio thread must not touch controls).
        /// While PureSignal is on and this is false, RX1 audio is muted during transmit (RX1 only carries the feedback copy).</summary>
        internal static volatile bool MonitorOn;

        private const int Ch = WdspTransmitter.TxChannel;
        private const int CapN = 32768;           // samples captured for delay estimation
        private const int RingN = 16384;          // TX history ring (power of two)
        private const int MaxLag = 8000;          // search 0..MaxLag samples
        private const double MinCorr = 0.7;       // normalised correlation to accept alignment

        private static bool singleCal =
            String.Equals(Environment.GetEnvironmentVariable("POWERSDR_WDSP_PS_MODE"), "single", StringComparison.OrdinalIgnoreCase);
        private static bool restoreCorr = EnvFlag("POWERSDR_WDSP_PS_RESTORE");
        private static double forcedHwPeak = EnvDouble("POWERSDR_WDSP_PS_HWPEAK", -1.0);
        private static double txDelayNs = EnvDouble("POWERSDR_WDSP_PS_TXDELAY_NS", 0.0);
        private static int forcedDelay = (int)EnvDouble("POWERSDR_WDSP_PS_DELAY", -1.0);
        private static double testDist = EnvDouble("POWERSDR_WDSP_PS_TESTDIST", 0.0);
        /// <summary>Test only: simulated feedback compression (0 = off).</summary>
        public static double TestDistortion { get { return testDist; } set { testDist = value < 0 ? 0 : value; } }
        private static readonly double forcedRot = EnvDouble("POWERSDR_WDSP_PS_ROT", Double.NaN);

        private static int ctrlForced = (int)EnvDouble("POWERSDR_WDSP_PS_CTRL", 2.0);
        private static int keyCount, variant, stage;
        private static bool failed, active, nativeInit, alignedOk, estimating;
        private static int rate = 192000;
        private static int delaySamples;
        private static double rotHz, rotPr = 1.0, rotPq = 0.0;
        private static double hwPeak = 1.0;       // engine "hardware peak" = TX amplitude at saturation (full scale = 1.0)
        private static double fbPeak = 0.056;      // measured feedback amplitude at full TX (used only by the test distortion)
        private static long samplesSinceKey;
        private static int capFill, estTries;
        private static float[] capTi, capTq, capRi, capRq;
        private static float[] ringI, ringQ;
        private static long ringPos;
        private static double[] bufTx, bufRx;
        private static int bufCap;
        private static volatile bool resultReady;
        private static volatile int resultDelay;
        private static volatile float resultCorr, resultPeak, resultHw;
        private static double resultRot;
        private static int lastGoodDelay = -1;
        // Delay that produced a converged calibration (seed: what the Flex-5000A over FireWire measured in every session at 192 kHz).
        private static int trustedDelay = 2576;
        private static int baseDelay, nudgeIdx;
        private static long lastNudgeAt;
        // POWERSDR_WDSP_PS_FRAC=1 adds the measured fractional residual, =-1 subtracts it (sign test), 0/unset ignores it.
        private static readonly double fracMode = EnvDouble("POWERSDR_WDSP_PS_FRAC", 0.0);
        private static readonly bool useFrac = fracMode != 0.0;
        private static readonly int[] nudgeOffsets = { 1, -1, 2, -2, 3, -3, 4, -4 };
        private static volatile float resultFrac;
        private static volatile bool resultFracBroad;
        private static volatile bool alignBroad;                 // alignment came from the broadband (speech) estimator: do not nudge it
        private static readonly long[] occ = new long[17];       // TX amplitude occupancy in 16 steps of hwPeak (+ overflow)
        private static long lastOccAt;
        private static double delayFrac, wI0, wI1, wI2, wI3;
        private static volatile bool resultGood;
        private static long lastInfoAt;
        private static int[] lastInfo = new int[16];
        private static bool correctingSeen;
        private static string corrFile;
        private const int MeterN = 8192;
        private static float[] mFbI, mFbQ, mTxI, mTxQ, mSrc;
        private static int mFill;
        private static long mNextAt;
        private static bool mBusy;
        private static readonly object logLock = new object();

        // Called once per audio block after the TX I/Q (outs[2], outs[3]) is final.
        internal static void Process(DSPTX tx, float** ins, float** outs, int count, bool receiving, bool wdspTxRunning)
        {
            if (!Enabled) { if (fdxWanted) RequestHwFdx(false); return; }
            try
            {
                if (receiving || !wdspTxRunning)
                {
                    if (active) KeyUp();
                    else if (fdxWanted) RequestHwFdx(false);
                    return;
                }
                if (tx == null || count <= 0 || ins[0] == null || ins[1] == null || outs[2] == null || outs[3] == null) return;

                if (!active)
                {
                    if (!KeyDown(tx, count)) { return; }
                }
                Block(tx, ins, outs, count);
                if (testDist > 0.0) ApplyVirtualAmp(outs, count);   // TEST ONLY: after PS has taken its copy
            }
            catch (Exception ex)
            {
                failed = true;
                Log("PS: DISABLED after exception: " + ex.GetType().Name + ": " + ex.Message);
                try { if (nativeInit) PsNative.SetPSMox(Ch, 0); } catch { }
            }
        }

        // TEST ONLY (TESTDIST > 0): a virtual amplifier. The TX I/Q that goes to the radio is compressed by
        // g = 1 - TESTDIST*|x|^2 AFTER PS has taken its reference copy, so the radio really transmits distorted
        // signal (visible on the panadapter and in the RX1 feedback) and PS correction can really clean it up.
        private static void ApplyVirtualAmp(float** outs, int count)
        {
            float* a = outs[2], b = outs[3];
            for (int k = 0; k < count; k++)
            {
                double x = a[k], y = b[k];
                double g = 1.0 - testDist * (x * x + y * y);
                a[k] = (float)(x * g); b[k] = (float)(y * g);
            }
        }

        // ---- "Full Duplex only while transmitting": switch the radio's hardware Full Duplex on for the transmission only ----
        /// <summary>When true, PureSignal turns the radio's Full Duplex on at key-down and back to the console's own setting at key-up.</summary>
        internal static volatile bool TxOnlyFdx = true;
        private static volatile bool fdxWanted;
        private static bool fdxApplied;
        private static readonly object fdxLock = new object();

        // Read-only: logs the RFIO board's I2C port (the relays that route RX1) so the real TX-time routing can be seen.
        // bits: 7 (128) K1 /TXMON, 8 (256) K4 /RXOUT, 12 (4096) K3 XVEN, 13 (8192) K2 RXIN, 6 (64) SO2R, 14 (16384) EXT/R
        private static void LogRfio(string when)
        {
            try
            {
                uint v = 0;
                FWC.I2C_HFIO(out v);
                Log("PS: RFIO port " + when + " = " + v + " (0x" + v.ToString("X4") + ") K1/TXMON bit7=" + ((v & 128) != 0 ? 1 : 0) +
                    " K4/RXOUT bit8=" + ((v & 256) != 0 ? 1 : 0) + " K2/RXIN bit13=" + ((v & 8192) != 0 ? 1 : 0) +
                    " K3/XVEN bit12=" + ((v & 4096) != 0 ? 1 : 0) + " SO2R bit6=" + ((v & 64) != 0 ? 1 : 0) + " EXT/R bit14=" + ((v & 16384) != 0 ? 1 : 0) +
                    " | console RX1 loop=" + (Audio.console != null ? Audio.console.RX1Loop.ToString() : "?"));
            }
            catch (Exception ex) { Log("PS: RFIO read failed: " + ex.Message); }
        }

        /// <summary>True = the feedback comes from an external coupler on the RX1 IN BNC; false = the radio's own PA sampler.</summary>
        internal static volatile bool ExternalFb;
        private static bool routeApplied, routeLoopChanged, routePreampForced;

        // During a PureSignal transmission: select the feedback path (RX1 loop OFF = internal sampler goes straight to RX1,
        // loop ON = RX1 listens to the RX1 IN BNC) and make sure the RX1 preamp is OFF (a preamp would overload RX1 with the sample).
        // Everything is put back for receive. Calls the FWC layer directly, so the console's own settings are not changed.
        private static void ApplyFeedbackRoute(bool on)
        {
            var c = Audio.console;
            if (c == null) return;
            if (on && !routeApplied)
            {
                bool wantLoop = ExternalFb;
                if (c.RX1Loop != wantLoop) { FWC.SetRX1Loop(wantLoop); routeLoopChanged = true; }
                if (c.FWCRX1Preamp) { FWC.SetTRXPreamp(false); routePreampForced = true; }
                routeApplied = true;
                Log("PS: feedback source " + (ExternalFb ? "EXTERNAL (RX1 IN BNC; the RX1 OUT cable must not feed RX1 IN)" : "INTERNAL (radio sampler, RX1 loop off)") +
                    (routeLoopChanged ? " - RX1 loop switched to " + (wantLoop ? "ON" : "OFF") + " for this transmission" : "") +
                    (routePreampForced ? " - RX1 preamp switched OFF for this transmission" : ""));
            }
            else if (!on && routeApplied)
            {
                if (routeLoopChanged) FWC.SetRX1Loop(c.RX1Loop);
                if (routePreampForced) FWC.SetTRXPreamp(c.FWCRX1Preamp);
                routeApplied = false; routeLoopChanged = false; routePreampForced = false;
                Log("PS: RX1 loop / preamp restored for receive");
            }
        }

        private static void RequestHwFdx(bool on)
        {
            if (fdxWanted == on) return;
            fdxWanted = on;
            ThreadPool.QueueUserWorkItem(delegate(object o)
            {
                try
                {
                    lock (fdxLock)
                    {
                        if (fdxWanted) ApplyFeedbackRoute(true);
                        else ApplyFeedbackRoute(false);      // put the RX1 loop / preamp back FIRST, before anything that can stall
                        bool consoleFdx = Audio.console != null && Audio.console.FullDuplex;
                        bool target = fdxWanted || consoleFdx;
                        if (target != fdxApplied)
                        {
                            FWC.SetFullDuplex(target);
                            fdxApplied = target;
                            Log("PS: radio hardware Full Duplex " + (target ? "ON" : "OFF") + " (only while transmitting)");
                        }
                    }
                }
                catch (Exception ex) { Log("PS: SetFullDuplex failed: " + ex.Message); }
            });
        }

        private static string lastRefusal = "";

        private static bool Refuse(string why)
        {
            status = "Idle: " + why;
            if (lastRefusal != why) { lastRefusal = why; Log("PS: idle - " + why); }
            return false;
        }

        private static bool KeyDown(DSPTX tx, int count)
        {
            DSPMode m = tx.CurrentDSPMode;
            if (!(m == DSPMode.LSB || m == DSPMode.USB || m == DSPMode.DSB || m == DSPMode.DIGL || m == DSPMode.DIGU))
                return Refuse("mode " + m + " is not supported (SSB/DSB/DIG only).");
            var c = Audio.console;
            if (c == null) return false;
            if (c.CurrentModel != Model.FLEX5000)
                return Refuse("PureSignal is only available on the Flex-5000A / 5000C.");
            if (!c.FullDuplex && !TxOnlyFdx)
                return Refuse("Full Duplex is OFF (click the Full Duplex button until it is red, or tick 'Full Duplex only while transmitting' on the PureSignal tab). RX1 does not run while transmitting.");
            lastRefusal = "";
            RequestHwFdx(true);
            rate = Audio.SampleRate1;
            if (!nativeInit)
            {
                Log("PS: first native call (PSControl reset) on WDSP channel " + Ch + ". If PowerSDR dies on the next line, this wdsp.dll has no PS engine on the TX channel - untick Enable PureSignal on the PureSignal tab (and delete ENABLE_PS.txt if it exists).");
                PsNative.SetPSControl(Ch, 1, 0, 0, 0);
                PsNative.SetPSFeedbackRate(Ch, rate);
                PsNative.SetPSMoxDelay(Ch, 0.0);
                PsNative.SetPSLoopDelay(Ch, 0.0);
                PsNative.SetPSTXDelay(Ch, txDelayNs * 1e-9);
                nativeInit = true;
                Log("PS: native PS engine reachable. rate=" + rate);
            }
            // RX1 raw I/Q is centred on the DDS IF (RXOsc); undo it so feedback tones sit at TX baseband.
            rotHz = Double.IsNaN(forcedRot) ? -ReadRxOsc(c) : forcedRot;
            rotPr = 1.0; rotPq = 0.0;
            Log("PS: key-down. mode=" + m + " feedback rotation=" + rotHz.ToString("F0", CultureInfo.InvariantCulture) + " Hz");

            if (ringI == null) { ringI = new float[RingN]; ringQ = new float[RingN]; }
            Array.Clear(ringI, 0, RingN); Array.Clear(ringQ, 0, RingN);
            ringPos = 0;
            if (capTi == null) { capTi = new float[CapN]; capTq = new float[CapN]; capRi = new float[CapN]; capRq = new float[CapN]; }
            capFill = 0; estTries = 0; samplesSinceKey = 0;
            mFill = 0; mNextAt = 0; lastInfoAt = 0; dispDone = false; curveRawLogged = false; curveFresh = false;
            calcBase = -1;
            imBefore = ""; imAfter = ""; imOffAfter = ""; imBeforeN = 0; imAfterN = 0; imOffAfterN = 0; imMeasN = 0; imEverApplied = false;
            alignedOk = false; estimating = false; resultReady = false;
            correctingSeen = false;
            hwPeak = forcedHwPeak > 0 ? forcedHwPeak : hwPeak;
            if (forcedDelay >= 0) { delaySamples = forcedDelay; SetFrac(0.0); alignedOk = true; StartCal(); Log("PS: delay forced to " + delaySamples + " samples"); }
            corrFile = CorrFileName(c);
            active = true;
            return true;
        }

        private static void StartCal()
        {
            if (forcedHwPeak > 0) PsNative.SetPSHWPeak(Ch, forcedHwPeak);
            else PsNative.SetPSHWPeak(Ch, hwPeak);
            keyCount++;
            variant = ctrlForced >= 1 && ctrlForced <= 6 ? ctrlForced : ((keyCount - 1) % 3) + 1;
            stage = 0;
            PsNative.SetPSControl(Ch, 1, 0, 0, 0);          // reset state machine
            // Restore AFTER the reset (a reset may clear the tables). Sequence 6 always restores.
            if ((restoreCorr || variant == 6) && corrFile != null && File.Exists(corrFile))
            {
                try { PsNative.PSRestoreCorr(Ch, corrFile); Log("PS: restored correction from " + corrFile); LoadCurve(corrFile); } catch (Exception ex) { Log("PS: restore failed: " + ex.Message); }
            }
            else if (variant == 6) Log("PS: sequence 6 (hold saved correction) but no saved correction file for this band: " + corrFile + " - run a two-tone with sequence 5 first.");
            if (variant >= 2) PsNative.SetPSRunCal(Ch, 1);
            PsNative.SetPSMox(Ch, 1);
            if (variant == 6) PsNative.SetPSControl(Ch, 0, 0, 0, 1);       // no calibration: just apply the restored correction
            else if (variant == 1)
            {
                if (singleCal) PsNative.SetPSControl(Ch, 0, 1, 0, 1);   // one manual calibration, then apply
                else PsNative.SetPSControl(Ch, 0, 0, 1, 1);             // auto calibrate and apply
            }
            else if (variant == 2 || variant == 4 || variant == 5) PsNative.SetPSControl(Ch, 0, 0, 1, 0);   // auto calibrate only; (2) turn-on added after the first calculation, (4) never
            else PsNative.SetPSControl(Ch, 0, 1, 0, 0);                    // one manual calibration; turn-on added when calibrated
            Log("PS: calibration started, START-UP SEQUENCE " + variant + ". hwPeak=" + hwPeak.ToString("F4", CultureInfo.InvariantCulture) + " delay=" + delaySamples + " samples");
        }

        private static void KeyUp()
        {
            active = false;
            LogImSummary();
            if (fdxWanted) RequestHwFdx(false);
            try
            {
                PsNative.SetPSMox(Ch, 0);
                if (correctingSeen && corrFile != null && variant != 6)
                {
                    PsNative.PSSaveCorr(Ch, corrFile);
                    SaveCurve(corrFile);
                    Log("PS: correction saved to " + corrFile);
                }
                status = "Idle (key up). Last delay " + delaySamples + " samples, correction " + (correctingSeen ? "was applied" : "was not applied");
                Log("PS: key-up. aligned=" + alignedOk + " delay=" + delaySamples + " correctingSeen=" + correctingSeen);
            }
            catch (Exception ex) { failed = true; Log("PS: DISABLED on key-up: " + ex.Message); }
        }

        private static void Block(DSPTX tx, float** ins, float** outs, int count)
        {
            float* ti = outs[2], tq = outs[3], ri = ins[0], rq = ins[1];

            // ---- rotate feedback, fill TX history ring ----
            double w = 2.0 * Math.PI * rotHz / rate;
            double cr = Math.Cos(w), ci = Math.Sin(w);
            double pr = rotPr, pq = rotPq;
            if (bufCap < count)
            {
                bufCap = count;
                bufTx = new double[2 * count]; bufRx = new double[2 * count];
            }
            for (int k = 0; k < count; k++)
            {
                double a = ri[k], b = rq[k];
                double xr = a * pr - b * pq;
                double xi = a * pq + b * pr;
                double npr = pr * cr - pq * ci;
                pq = pr * ci + pq * cr; pr = npr;
                bufRx[2 * k] = xr; bufRx[2 * k + 1] = xi;

                int ri_ = (int)((ringPos + k) & (RingN - 1));
                ringI[ri_] = ti[k]; ringQ[ri_] = tq[k];
                if (alignedOk)
                {
                    double m = Math.Sqrt((double)ti[k] * ti[k] + (double)tq[k] * tq[k]);
                    int ob = (int)(m / (hwPeak > 0 ? hwPeak : 1.0) * 16.0); if (ob > 16) ob = 16;
                    occ[ob]++;
                }

                if (capFill < CapN && !alignedOk)
                {
                    capTi[capFill] = ti[k]; capTq[capFill] = tq[k];
                    capRi[capFill] = ri[k]; capRq[capFill] = rq[k];
                    capFill++;
                }
            }
            double mag = Math.Sqrt(pr * pr + pq * pq);
            if (mag > 0) { pr /= mag; pq /= mag; }
            rotPr = pr; rotPq = pq;
            samplesSinceKey += count;

            // ---- delay estimation ----
            if (!alignedOk)
            {
                if (resultReady)
                {
                    resultReady = false; estimating = false;
                    if (resultGood)
                    {
                        // The measured fractional residual (two-line phase) turned out to be biased by distortion lines
                        // and made every calculation fail on the Flex-5000A, so it is OFF unless POWERSDR_WDSP_PS_FRAC=1.
                        double total = (double)resultDelay + (resultFracBroad ? (double)resultFrac : (useFrac ? (fracMode < 0 ? -(double)resultFrac : (double)resultFrac) : 0.0));
                        int di = (int)Math.Floor(total);
                        delaySamples = di;
                        lastGoodDelay = di;
                        baseDelay = di; nudgeIdx = 0; lastNudgeAt = 0; alignBroad = resultFracBroad; Array.Clear(occ, 0, occ.Length); lastOccAt = 0;
                        SetFrac(total - di);                                       // fractional part, 0..1
                        Log("PS: feedback rotation measured = " + resultRot.ToString("F2", CultureInfo.InvariantCulture) + " Hz (assumed from RXOsc: " + rotHz.ToString("F0", CultureInfo.InvariantCulture) + " Hz)");
                        rotHz = resultRot;
                        fbPeak = resultHw;
                        hwPeak = forcedHwPeak > 0 ? forcedHwPeak : 1.0;
                        alignedOk = true;
                        status = "Aligned (delay " + delaySamples + " samples), starting calibration...";
                        Log("PS: aligned. TX->RX1 delay=" + delaySamples + " + " + delayFrac.ToString("F3", CultureInfo.InvariantCulture) + " samples (" + (delaySamples * 1000.0 / rate).ToString("F3", CultureInfo.InvariantCulture) +
                            " ms) correlation=" + resultCorr.ToString("F3", CultureInfo.InvariantCulture) + " feedback peak=" + Db(resultPeak) + " dBFS");
                        StartCal();
                    }
                    else
                    {
                        estTries++;
                        capFill = 0;
                        if (estTries >= 40) { Log("PS: giving up on this transmission (no usable feedback found)."); estTries = 999; }
                    }
                }
                else if (!estimating && capFill >= CapN && estTries < 40)
                {
                    estimating = true;
                    float[] a = (float[])capTi.Clone(), b = (float[])capTq.Clone();
                    float[] c2 = (float[])capRi.Clone(), d = (float[])capRq.Clone();
                    bool firstWindow = estTries == 0;
                    int sr = rate;
                    ThreadPool.QueueUserWorkItem(delegate(object o) { Estimate(a, b, c2, d, firstWindow, sr); });
                }
                ringPos += count;
                return;
            }

            // ---- aligned: feed pscc with TX delayed by delaySamples ----
            for (int k = 0; k < count; k++)
            {
                long idx = ringPos + k - delaySamples;
                if (idx < 2) { bufTx[2 * k] = 0; bufTx[2 * k + 1] = 0; }
                else if (delayFrac == 0.0)
                {
                    int j = (int)(idx & (RingN - 1));
                    bufTx[2 * k] = ringI[j]; bufTx[2 * k + 1] = ringQ[j];
                }
                else
                {
                    // value at (idx - frac): cubic Lagrange over idx+1, idx, idx-1, idx-2
                    int ja = (int)((idx + 1) & (RingN - 1)), jb = (int)(idx & (RingN - 1));
                    int jc = (int)((idx - 1) & (RingN - 1)), jd = (int)((idx - 2) & (RingN - 1));
                    bufTx[2 * k] = wI0 * ringI[ja] + wI1 * ringI[jb] + wI2 * ringI[jc] + wI3 * ringI[jd];
                    bufTx[2 * k + 1] = wI0 * ringQ[ja] + wI1 * ringQ[jb] + wI2 * ringQ[jc] + wI3 * ringQ[jd];
                }
            }
            ringPos += count;
            if (false && testDist > 0.0 && fbPeak > 0.0)   // old feedback-side simulation, replaced by ApplyVirtualAmp
            {
                // simulated amplifier compression: gain falls with the squared amplitude relative to the feedback peak
                double inv = 1.0 / fbPeak;
                for (int k = 0; k < count; k++)
                {
                    double a = bufRx[2 * k], b = bufRx[2 * k + 1];
                    double u2 = (a * a + b * b) * inv * inv;
                    double g = 1.0 - testDist * u2;
                    bufRx[2 * k] = a * g; bufRx[2 * k + 1] = b * g;
                }
            }
            if (samplesSinceKey > mNextAt && !mBusy)
            {
                if (mFbI == null) { mFbI = new float[MeterN]; mFbQ = new float[MeterN]; mTxI = new float[MeterN]; mTxQ = new float[MeterN]; mSrc = new float[MeterN]; }
                for (int k = 0; k < count && mFill < MeterN; k++)
                {
                    mFbI[mFill] = (float)bufRx[2 * k]; mFbQ[mFill] = (float)bufRx[2 * k + 1];
                    mTxI[mFill] = (float)bufTx[2 * k]; mTxQ[mFill] = (float)bufTx[2 * k + 1];
                    mSrc[mFill] = ins[2] != null ? ins[2][k] : 0.0f;
                    mFill++;
                }
                if (mFill >= MeterN)
                {
                    float[] fi = (float[])mFbI.Clone(), fq = (float[])mFbQ.Clone(), xi2 = (float[])mTxI.Clone(), xq = (float[])mTxQ.Clone(), src = (float[])mSrc.Clone();
                    mFill = 0; mNextAt = samplesSinceKey + 2L * rate; mBusy = true;
                    int sr2 = rate;
                    ThreadPool.QueueUserWorkItem(delegate(object o) { try { MeterIm(fi, fq, xi2, xq, src, sr2); } finally { mBusy = false; } });
                }
            }
            fixed (double* t = bufTx, r = bufRx)
                PsNative.pscc(Ch, count, t, r);

            if (samplesSinceKey - lastInfoAt > (samplesSinceKey < 6L * rate ? rate / 4 : rate))
            {
                lastInfoAt = samplesSinceKey;
                ReportInfo();
            }
        }

        // ---- Correction curve for the Setup display: gain (dB) and phase (degrees) against TX amplitude (0..1) ----
        internal static volatile float[] CurveX, CurveGain, CurvePhase;
        internal static string CurveNote = "";
        internal static volatile int CurveStamp;
        private static double[] cvX, cvYm, cvYc, cvYs, cvXm, cvYmc, cvXa, cvYa;
        private static bool curveRawLogged, curveFresh;

        private static void CaptureCurve()
        {
            try
            {
                const int n = 16384;
                if (cvX == null)
                { cvX = new double[n]; cvYm = new double[n]; cvYc = new double[n]; cvYs = new double[n]; cvXm = new double[n]; cvYmc = new double[n]; cvXa = new double[n]; cvYa = new double[n]; }
                int ns = 0, cp = 0; double ph = 0;
                fixed (double* px = cvX, pym = cvYm, pyc = cvYc, pys = cvYs, pxm = cvXm, pymc = cvYmc, pxa = cvXa, pya = cvYa)
                {
                    PsNative.GetPSDisp(Ch, px, pym, pyc, pys, pxm, pymc, pxa, pya, &ns, &cp, &ph);
                }
                if (cp < 8 || cp > n) return;
                if (!curveRawLogged)
                {
                    curveRawLogged = true;
                    var sb = new System.Text.StringBuilder("PS: correction curve raw (xm_cor / ym_cor / ya_cor), cpts=" + cp + ": ");
                    for (int k = 0; k < 6; k++)
                    {
                        int i = k * (cp - 1) / 5;
                        sb.Append(cvXm[i].ToString("F4", CultureInfo.InvariantCulture)).Append('/').Append(cvYmc[i].ToString("F4", CultureInfo.InvariantCulture)).Append('/').Append(cvYa[i].ToString("F4", CultureInfo.InvariantCulture)).Append("  ");
                    }
                    Log(sb.ToString());
                }
                // ym_cor may be the correction GAIN (about 1.0) or the corrected OUTPUT amplitude (rising from 0 like x). Decide from the data.
                double xl = cvXm[cp - 1], yl = cvYmc[cp - 1];
                bool isOutput = xl > 0.05 && Math.Abs(yl) > 0.05 && Math.Abs(yl) < 3.0 * xl && Math.Abs(cvYmc[0]) < 0.5 * Math.Abs(yl);
                double pmax = 0; for (int i = 0; i < cp; i++) if (Math.Abs(cvYa[i]) > pmax) pmax = Math.Abs(cvYa[i]);
                double pscale = pmax < 3.2 ? 180.0 / Math.PI : 1.0;                       // radians -> degrees if it looks like radians
                float[] cx = new float[cp], cg = new float[cp], cph = new float[cp];
                for (int i = 0; i < cp; i++)
                {
                    double xv = cvXm[i];
                    double g = isOutput ? (xv > 0.02 ? cvYmc[i] / xv : 1.0) : cvYmc[i];
                    double db = 20.0 * Math.Log10(Math.Max(Math.Abs(g), 1e-6));
                    cx[i] = (float)xv; cg[i] = (float)Math.Max(-20.0, Math.Min(20.0, db)); cph[i] = (float)(cvYa[i] * pscale);
                }
                CurveX = cx; CurveGain = cg; CurvePhase = cph;
                CurveNote = "live correction from this calibration";
                curveFresh = true; CurveStamp++;
            }
            catch { }
        }

        private static void SaveCurve(string file)
        {
            try
            {
                float[] x = CurveX, g = CurveGain, p = CurvePhase;
                if (!curveFresh || x == null || file == null) return;
                var sb = new System.Text.StringBuilder("x,gain_db,phase_deg\n");
                for (int i = 0; i < x.Length; i += Math.Max(1, x.Length / 256))
                    sb.Append(x[i].ToString("G6", CultureInfo.InvariantCulture)).Append(',').Append(g[i].ToString("G6", CultureInfo.InvariantCulture)).Append(',').Append(p[i].ToString("G6", CultureInfo.InvariantCulture)).Append('\n');
                File.WriteAllText(file + ".curve.csv", sb.ToString());
            }
            catch { }
        }

        private static void LoadCurve(string file)
        {
            try
            {
                string f = file + ".curve.csv";
                if (!File.Exists(f)) { CurveNote = "no curve saved with this correction (run sequence 5 again to record one)"; CurveStamp++; return; }
                string[] lines = File.ReadAllLines(f);
                var lx = new System.Collections.Generic.List<float>(); var lg = new System.Collections.Generic.List<float>(); var lp = new System.Collections.Generic.List<float>();
                for (int i = 1; i < lines.Length; i++)
                {
                    string[] t = lines[i].Split(',');
                    if (t.Length < 3) continue;
                    lx.Add(float.Parse(t[0], CultureInfo.InvariantCulture)); lg.Add(float.Parse(t[1], CultureInfo.InvariantCulture)); lp.Add(float.Parse(t[2], CultureInfo.InvariantCulture));
                }
                if (lx.Count < 2) return;
                CurveX = lx.ToArray(); CurveGain = lg.ToArray(); CurvePhase = lp.ToArray();
                CurveNote = "saved correction, recorded " + File.GetLastWriteTime(f).ToString("yyyy-MM-dd HH:mm");
                curveFresh = false; CurveStamp++;
            }
            catch { }
        }

        private static bool dispDone;

        private static void DumpDisp()
        {
            int n = 16384;
            double[] x = new double[n], ym = new double[n], yc = new double[n], ys = new double[n], xm = new double[n], ymc = new double[n], xa = new double[n], ya = new double[n];
            int ns = 0, cp = 0; double ph = 0, mx = 0, hw = 0;
            fixed (double* px = x, pym = ym, pyc = yc, pys = ys, pxm = xm, pymc = ymc, pxa = xa, pya = ya)
            {
                PsNative.GetPSDisp(Ch, px, pym, pyc, pys, pxm, pymc, pxa, pya, &ns, &cp, &ph);
            }
            PsNative.GetPSMaxTX(Ch, &mx); PsNative.GetPSHWPeak(Ch, &hw);
            double ymax = 0, ycmax = 0, yamax = 0, yamin = 0; int cnt = Math.Max(0, Math.Min(cp, n));
            for (int i = 0; i < Math.Min(Math.Max(ns, 0), n); i++) { if (Math.Abs(ym[i]) > ymax) ymax = Math.Abs(ym[i]); if (Math.Abs(yc[i]) > ycmax) ycmax = Math.Abs(yc[i]); }
            for (int i = 0; i < cnt; i++) { if (ya[i] > yamax) yamax = ya[i]; if (ya[i] < yamin) yamin = ya[i]; }
            Log("PS: DISP dump (sequence " + variant + "): nsamps=" + ns + " cpts=" + cp + " phsref=" + ph.ToString("F1", CultureInfo.InvariantCulture) + " deg maxTX=" + mx.ToString("F4", CultureInfo.InvariantCulture) +
                " hwPeak(engine)=" + hw.ToString("F4", CultureInfo.InvariantCulture) + " max|meas|=" + ymax.ToString("F4", CultureInfo.InvariantCulture) + " max|fit|=" + ycmax.ToString("F4", CultureInfo.InvariantCulture) +
                " corr y range " + yamin.ToString("F4", CultureInfo.InvariantCulture) + ".." + yamax.ToString("F4", CultureInfo.InvariantCulture));
        }

        private static void SetFrac(double f)
        {
            if (f < 0.0) { f = 0.0; }          // we only delay forward; a small negative residual is ignored
            if (f > 0.99) f = 0.99;
            delayFrac = f;
            double t = -f;                     // nodes at +1, 0, -1, -2 ; target position -f
            wI0 = t * (t + 1) * (t + 2) / 6.0;
            wI1 = -(t - 1) * (t + 1) * (t + 2) / 2.0;
            wI2 = t * (t - 1) * (t + 2) / 2.0;
            wI3 = -(t - 1) * t * (t + 1) / 6.0;
        }

        private static int calcBase = -1;

        private static void ReportInfo()
        {
            int* info = stackalloc int[16];
            for (int i = 0; i < 16; i++) info[i] = 0;
            PsNative.GetPSInfo(Ch, info);
            bool changed = false;
            for (int i = 0; i < 16; i++) if (info[i] != lastInfo[i]) { changed = true; lastInfo[i] = info[i]; }
            // Thetis convention (from memory, unverified here): info[4]=feedback level, info[14]=correcting, info[15]=cal state.
            if (info[14] == 1) correctingSeen = true;
            status = (info[14] == 1 ? "CORRECTING" : "Calibrating") + " - calc count " + info[5] + ", feedback level " + info[4] + "/256, delay " + delaySamples + " samples";
            if (calcBase < 0) calcBase = info[5];          // WDSP keeps its counters between key-downs: count only new calculations
            if (variant == 5 && info[5] - calcBase >= 4 && stage < 3)
            {
                stage = 3;
                trustedDelay = delaySamples;
                PsNative.SetPSControl(Ch, 0, 0, 1, 1);
                Log("PS: converged for " + (info[5] - calcBase) + " new calculations (total " + info[5] + ") - turn-on added, correction now held (sequence 5).");
            }
            if (info[5] >= 1 && stage < 3 && (variant == 2 || variant == 3))
            {
                stage = 3;
                if (variant == 2) PsNative.SetPSControl(Ch, 0, 0, 1, 1); else PsNative.SetPSControl(Ch, 0, 0, 0, 1);
                Log("PS: first calculation done (calc count " + info[5] + ") - turn-on added (sequence " + variant + ").");
            }
            // No successful calculation after a few seconds: the whole-sample alignment may be 1-4 samples off.
            // Try neighbouring delays (the engine succeeded at 1615/1616 on the test rig and failed at 1613).
            if (!correctingSeen && variant != 6 && info[5] == 0 && alignedOk && !alignBroad && baseDelay > 0 && nudgeIdx < nudgeOffsets.Length
                && samplesSinceKey - lastNudgeAt > 4L * rate && samplesSinceKey > 5L * rate)
            {
                lastNudgeAt = samplesSinceKey;
                delaySamples = baseDelay + nudgeOffsets[nudgeIdx];
                nudgeIdx++;
                SetFrac(0.0);
                stage = 0;
                Log("PS: no successful calculation yet - trying TX->RX1 delay " + delaySamples + " samples (base " + baseDelay + ").");
                StartCal();
            }
            if (alignedOk && info[5] == 0 && samplesSinceKey - lastOccAt > 3L * rate)
            {
                lastOccAt = samplesSinceKey;
                long tot = 0; for (int i = 0; i < 17; i++) tot += occ[i];
                if (tot > 0)
                {
                    var ob = new System.Text.StringBuilder("PS: TX amplitude occupancy, % of samples in 16 steps of hwPeak " + hwPeak.ToString("F2", CultureInfo.InvariantCulture) + " (lowest first, last = above hwPeak): ");
                    for (int i = 0; i < 17; i++) { if (i > 0) ob.Append(' '); ob.Append((100.0 * occ[i] / tot).ToString("F1", CultureInfo.InvariantCulture)); }
                    Log(ob.ToString());
                }
                Array.Clear(occ, 0, occ.Length);
            }
            if (!dispDone && samplesSinceKey > 3L * rate) { dispDone = true; DumpDisp(); }
            if (variant != 6 && correctingSeen) CaptureCurve();
            if (changed)
            {
                var sb = new System.Text.StringBuilder("PS: info [");
                for (int i = 0; i < 16; i++) { if (i > 0) sb.Append(' '); sb.Append(info[i]); }
                sb.Append("]  (4=feedback level /256, 5=calcs that succeeded, 7=calc attempts, 13=dog count, 14=correcting, 15=state: 0 reset 1 wait 2 moxdelay 3 setup 4 collect 5 moxcheck 6 calc 7 delay 8 stayon 9 turnon)");
                Log(sb.ToString());
            }
        }

        // ---- runs on a worker thread ----
        private static void Estimate(float[] ti, float[] tq, float[] ri, float[] rq, bool firstWindow, int sr)
        {
            try
            {
                int n = ti.Length;
                // energy / level checks
                double et = 0, er = 0, pt = 0, pr = 0;
                for (int k = 0; k < n; k++)
                {
                    double a = ti[k] * ti[k] + tq[k] * tq[k], b = ri[k] * ri[k] + rq[k] * rq[k];
                    et += a; er += b;
                    if (a > pt) pt = a; if (b > pr) pr = b;
                }
                double txPeak = Math.Sqrt(pt), rxPeak = Math.Sqrt(pr);
                double txRms = Math.Sqrt(et / n);
                if (txRms < 0.02)
                {
                    Log("PS: waiting - TX signal too small to align yet (rms " + Db(txRms) + " dBFS). Speak / start the two-tone.");
                    resultGood = false; resultReady = true; return;
                }
                if (rxPeak < 0.0056 || rxPeak > 0.5) // -45 .. -6 dBFS
                {
                    Log("PS: feedback level " + Db(rxPeak) + " dBFS is outside -45..-6 dBFS. " +
                        (rxPeak > 0.5 ? "Too strong - reduce drive or add attenuation before RX1." : "Too weak - check Full Duplex / feedback path / attenuation."));
                    resultGood = false; resultReady = true; return;
                }

                // ---- 1. coarse frequency offset between RX1 and TX from the magnitude spectra ----
                double dHz = EstimateOffset(ti, tq, ri, rq, sr);
                if (Double.IsNaN(dHz)) { Log("PS: could not find any spectral match between RX1 and TX."); resultGood = false; resultReady = true; return; }
                double rot0 = -dHz;
                {
                    double ww = 2.0 * Math.PI * rot0 / sr, cs = Math.Cos(ww), sn = Math.Sin(ww);
                    double qr = 1.0, qq = 0.0;
                    for (int k = 0; k < n; k++)
                    {
                        double a = ri[k], b = rq[k];
                        ri[k] = (float)(a * qr - b * qq); rq[k] = (float)(a * qq + b * qr);
                        double nq = qr * cs - qq * sn; qq = qr * sn + qq * cs; qr = nq;
                        if ((k & 1023) == 1023) { double mg0 = Math.Sqrt(qr * qr + qq * qq); qr /= mg0; qq /= mg0; }
                    }
                }
                int N = 65536;
                double[] aR = new double[N], aI = new double[N], bR = new double[N], bI = new double[N];
                for (int k = 0; k < n; k++) { aR[k] = ti[k]; aI[k] = tq[k]; bR[k] = ri[k]; bI[k] = rq[k]; }
                Fft(aR, aI, false); Fft(bR, bI, false);
                // xcorr[d] = sum_n rx[n+d] * conj(tx[n])  ->  IFFT( RX * conj(TX) ); peak at the delay
                double[] cR = new double[N], cI = new double[N];
                for (int k = 0; k < N; k++)
                {
                    cR[k] = bR[k] * aR[k] + bI[k] * aI[k];
                    cI[k] = bI[k] * aR[k] - bR[k] * aI[k];
                }
                Fft(cR, cI, true);
                double norm = Math.Sqrt(et * er);
                int lagMax = Math.Min(MaxLag, N / 2);
                double[] mg = new double[lagMax + 1];
                int best = 0; double bestV = -1;
                for (int d = 0; d <= lagMax; d++)
                {
                    mg[d] = Math.Sqrt(cR[d] * cR[d] + cI[d] * cI[d]) / norm;
                    if (mg[d] > bestV) { bestV = mg[d]; best = d; }
                }
                // ambiguity: another distinct peak nearly as strong (periodic signal such as a two-tone)
                var cands = new System.Collections.Generic.List<int>();
                for (int d = 2; d < lagMax - 1; d++)
                    if (mg[d] > 0.85 * bestV && mg[d] >= mg[d - 1] && mg[d] >= mg[d + 1] && mg[d] >= mg[d - 2] && mg[d] >= mg[d + 2]) cands.Add(d);
                int chosen = best;
                string how = "unique peak";
                if (cands.Count > 1)
                {
                    int trustedPick = -1;
                    if (firstWindow && trustedDelay >= 0)
                    {
                        // The two-tone is periodic, so several delays fit equally well. The real FireWire delay is the same on every key-down
                        // (about 2575 samples at 192 kHz on the Flex-5000A, 13.4 ms), whereas the ramp estimate moves with the moment the
                        // radio's Full Duplex switches on. Prefer the candidate nearest the trusted delay.
                        int tb = int.MaxValue;
                        foreach (int cdd in cands) { int dd = Math.Abs(cdd - trustedDelay); if (dd < tb) { tb = dd; trustedPick = cdd; } }
                        if (tb > 200) trustedPick = -1;
                        else { chosen = trustedPick; how = cands.Count + " equal peaks (periodic signal); chose the one nearest the trusted delay " + trustedDelay + " (off by " + tb + ")"; }
                    }
                    if (trustedPick >= 0) { }
                    else if (firstWindow)
                    {
                        int coarse = CoarseFromEnvelope(ti, tq, ri, rq);
                        int bd = int.MaxValue;
                        foreach (int cdd in cands) { int dd = Math.Abs(cdd - coarse); if (dd < bd) { bd = dd; chosen = cdd; } }
                        how = cands.Count + " equal peaks (periodic signal); chose the one nearest the key-down ramp estimate " + coarse + " (off by " + bd + ")";
                        if (bd > 400) { Log("PS: ramp estimate does not agree with any correlation peak; will retry. " + how); resultGood = false; resultReady = true; return; }
                    }
                    else if (lastGoodDelay >= 0)
                    {
                        int bd = int.MaxValue;
                        foreach (int cdd in cands) { int dd = Math.Abs(cdd - lastGoodDelay); if (dd < bd) { bd = dd; chosen = cdd; } }
                        how = cands.Count + " equal peaks; chose the one nearest the previous good delay " + lastGoodDelay + " (off by " + bd + ")";
                    }
                    else
                    {
                        Log("PS: " + cands.Count + " equally strong delay candidates (periodic TX signal) and no key-down ramp in this window; will retry. Use voice, or set POWERSDR_WDSP_PS_DELAY.");
                        resultGood = false; resultReady = true; return;
                    }
                }
                double corr = mg[chosen];
                // feedback amplitude at full TX amplitude (hardware peak): rx peak over samples where tx is near its max
                double hw = 0; double thr = 0.85 * txPeak;
                for (int k = 0; k + chosen < n; k++)
                {
                    double a = Math.Sqrt(ti[k] * (double)ti[k] + tq[k] * (double)tq[k]);
                    if (a >= thr)
                    {
                        double b = Math.Sqrt(ri[k + chosen] * (double)ri[k + chosen] + rq[k + chosen] * (double)rq[k + chosen]);
                        if (b > hw) hw = b;
                    }
                }
                hw = hw / txPeak; // feedback per unit TX amplitude, at TX amplitude 1.0
                Log("PS: delay search: best=" + best + " chosen=" + chosen + " (" + how + ") corr=" + corr.ToString("F3", CultureInfo.InvariantCulture) +
                    " txPeak=" + Db(txPeak) + " rxPeak=" + Db(rxPeak) + " hwPeak=" + hw.ToString("F4", CultureInfo.InvariantCulture));
                if (corr < MinCorr)
                {
                    Log("PS: correlation " + corr.ToString("F3", CultureInfo.InvariantCulture) + " is below " + MinCorr + " - the feedback does not look like the TX (wrong rotation / no feedback path). PS not started.");
                    resultGood = false; resultReady = true; return;
                }
                // ---- 2. fine frequency: phase slope of rx[k+d]*conj(tx[k]) ----
                double sr_ = 0, si_ = 0;
                double pzr = 0, pzi = 0; bool havePrev = false;
                for (int k = 0; k + chosen < n; k++)
                {
                    double xr = ri[k + chosen] * (double)ti[k] + rq[k + chosen] * (double)tq[k];
                    double xi = rq[k + chosen] * (double)ti[k] - ri[k + chosen] * (double)tq[k];
                    if (havePrev) { sr_ += xr * pzr + xi * pzi; si_ += xi * pzr - xr * pzi; }
                    pzr = xr; pzi = xi; havePrev = true;
                }
                double fres = Math.Atan2(si_, sr_) / (2.0 * Math.PI) * sr;
                resultRot = rot0 - fres;
                // The feedback comes through a digital path, so its rotation is exact. The phase-slope estimate is only
                // trustworthy for a clean two-tone; on speech it returned 11 Hz of error. Keep the coarse value then.
                if (Math.Abs(fres) > 3.0)
                {
                    Log("PS: frequency residual " + fres.ToString("F2", CultureInfo.InvariantCulture) + " Hz is not credible (digital path) - using the coarse value " + rot0.ToString("F2", CultureInfo.InvariantCulture) + " Hz.");
                    resultRot = rot0;
                }
                Log("PS: frequency: RX1 sits " + dHz.ToString("F1", CultureInfo.InvariantCulture) + " Hz from TX (coarse), residual " + fres.ToString("F2", CultureInfo.InvariantCulture) + " Hz");
                double frac = FracDelay(ti, tq, ri, rq, chosen, sr);
                resultFrac = (float)frac;
                resultDelay = chosen; resultCorr = (float)corr; resultPeak = (float)rxPeak; resultHw = (float)hw;
                resultGood = true; resultReady = true;
            }
            catch (Exception ex)
            {
                Log("PS: estimator exception: " + ex.Message);
                resultGood = false; resultReady = true;
            }
        }

        // IM3 / IM5 of the two strongest tones, for the feedback as PS sees it and for the (aligned) TX.
        private static string ImLine(float[] re0, float[] im0, int sr)
        {
            int n = re0.Length;
            double[] re = new double[n], im = new double[n];
            for (int k = 0; k < n; k++) { double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (n - 1)); re[k] = re0[k] * w; im[k] = im0[k] * w; }
            Fft(re, im, false);
            double[] pw = new double[n];
            for (int k = 0; k < n; k++) pw[k] = re[k] * re[k] + im[k] * im[k];
            double df = (double)sr / n;
            int sep = Math.Max(2, (int)(150.0 / df));
            int p1 = 0; for (int k = 0; k < n; k++) if (pw[k] > pw[p1]) p1 = k;
            int p2 = -1; double v2 = -1;
            for (int k = 0; k < n; k++)
            {
                int dd = Math.Abs(k - p1); dd = Math.Min(dd, n - dd);
                if (dd > sep && pw[k] > v2) { v2 = pw[k]; p2 = k; }
            }
            if (p2 < 0) return "no tones";
            int a = p1, b = p2;
            int sa = a > n / 2 ? a - n : a, sb = b > n / 2 ? b - n : b;
            if (sa > sb) { int t = sa; sa = sb; sb = t; t = a; a = b; b = t; }
            int d = sb - sa;
            double tone = 0.5 * (Pk(pw, sa, n) + Pk(pw, sb, n));
            string r = "tones " + (sa * df).ToString("F0", CultureInfo.InvariantCulture) + "/" + (sb * df).ToString("F0", CultureInfo.InvariantCulture) + " Hz";
            r += " IM3 " + RelDb(Pk(pw, sa - d, n), tone) + "/" + RelDb(Pk(pw, sb + d, n), tone) + " dBc";
            r += " IM5 " + RelDb(Pk(pw, sa - 2 * d, n), tone) + "/" + RelDb(Pk(pw, sb + 2 * d, n), tone) + " dBc";
            return r;
        }

        private static double Pk(double[] pw, int bin, int n)
        {
            double m = 0;
            for (int j = -2; j <= 2; j++) { int k = (((bin + j) % n) + n) % n; if (pw[k] > m) m = pw[k]; }
            return m;
        }

        private static string RelDb(double p, double tone)
        {
            if (p <= 0 || tone <= 0) return "-inf";
            return (10.0 * Math.Log10(p / tone)).ToString("F1", CultureInfo.InvariantCulture);
        }

        // The strongest spectral lines (frequency Hz / level dBc relative to the strongest), strongest first.
        private static string PeakList(float[] re0, float[] im0, int sr, int count)
        {
            int n = re0.Length;
            double[] re = new double[n], im = new double[n];
            for (int k = 0; k < n; k++) { double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (n - 1)); re[k] = re0[k] * w; im[k] = im0[k] * w; }
            Fft(re, im, false);
            double[] pw = new double[n];
            double top = 0;
            for (int k = 0; k < n; k++) { pw[k] = re[k] * re[k] + im[k] * im[k]; if (pw[k] > top) top = pw[k]; }
            if (top <= 0) return "none";
            double df = (double)sr / n;
            var used = new bool[n];
            var sb = new System.Text.StringBuilder();
            for (int c = 0; c < count; c++)
            {
                int best = -1; double bv = 0;
                for (int k = 0; k < n; k++)
                    if (!used[k] && pw[k] > bv && pw[k] >= pw[(k + n - 1) % n] && pw[k] >= pw[(k + 1) % n]) { bv = pw[k]; best = k; }
                if (best < 0) break;
                double db = 10.0 * Math.Log10(bv / top);
                if (db < -75.0) break;
                int sgn = best > n / 2 ? best - n : best;
                if (sb.Length > 0) sb.Append("  ");
                sb.Append((sgn * df).ToString("F0", CultureInfo.InvariantCulture)).Append("/").Append(db.ToString("F1", CultureInfo.InvariantCulture));
                for (int j = -6; j <= 6; j++) used[((best + j) % n + n) % n] = true;   // skip this line's skirt
            }
            return sb.ToString();
        }

        // ---- spectrum for the Setup display: +-8 kHz around the carrier, dB relative to each trace's own peak ----
        public const double SpecSpanHz = 8000.0;     // half width shown
        public static float[] SpecFb = new float[683];
        public static float[] SpecTx = new float[683];
        public static volatile int SpecStamp;

        private static void UpdateSpectrum(float[] fi, float[] fq, float[] ti, float[] tq, int sr)
        {
            int n = fi.Length;                       // power of two (MeterN)
            int half = (int)(SpecSpanHz * n / sr);   // bins from the centre to the edge
            int nb = 2 * half + 1;
            double[] ar = new double[n], ai = new double[n], br = new double[n], bi = new double[n];
            for (int k = 0; k < n; k++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (n - 1));
                ar[k] = ti[k] * w; ai[k] = tq[k] * w; br[k] = fi[k] * w; bi[k] = fq[k] * w;
            }
            Fft(ar, ai, false); Fft(br, bi, false);
            double mt = 1e-30, mf = 1e-30;
            for (int j = 0; j < nb; j++)
            {
                int idx = ((j - half) + n) % n;
                double pt = ar[idx] * ar[idx] + ai[idx] * ai[idx], pf = br[idx] * br[idx] + bi[idx] * bi[idx];
                if (pt > mt) mt = pt; if (pf > mf) mf = pf;
            }
            float[] st = new float[nb], sf = new float[nb];
            for (int j = 0; j < nb; j++)
            {
                int idx = ((j - half) + n) % n;
                double pt = ar[idx] * ar[idx] + ai[idx] * ai[idx], pf = br[idx] * br[idx] + bi[idx] * bi[idx];
                st[j] = (float)(10.0 * Math.Log10(pt / mt + 1e-12));
                sf[j] = (float)(10.0 * Math.Log10(pf / mf + 1e-12));
            }
            SpecTx = st; SpecFb = sf; SpecStamp = SpecStamp + 1;
        }

        private static string imBefore = "", imAfter = "", imOffAfter = "";
        private static int imBeforeN, imAfterN, imOffAfterN, imMeasN;
        private static bool imEverApplied;

        private static double ParseWorstIm3(string line)
        {
            try
            {
                Match m = Regex.Match(line, @"IM3 (-?[0-9.]+|-inf)/(-?[0-9.]+|-inf)");
                if (!m.Success) return -999.0;
                double a = m.Groups[1].Value == "-inf" ? -999.0 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double b = m.Groups[2].Value == "-inf" ? -999.0 : double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                return Math.Max(a, b);
            }
            catch { return -999.0; }
        }

        private static void LogImSummary()
        {
            try
            {
                Log("PS: IM SUMMARY (what the amplifier produced, as seen by RX1) | correction was applied in " + imAfterN + " of " + imMeasN +
                    " measurements (WDSP switches it off while it recalculates) | before: " +
                    (imBeforeN > 0 ? imBefore : "no measurement before the correction was first applied") +
                    " | correction ON (last): " + (imAfterN > 0 ? imAfter : "never applied") +
                    (imOffAfterN > 0 ? " | correction off again (last): " + imOffAfter : ""));
            }
            catch { }
        }

        private static void MeterIm(float[] fi, float[] fq, float[] ti, float[] tq, float[] src, int sr)
        {
            try { UpdateSpectrum(fi, fq, ti, tq, sr); } catch { }
            try
            {
                string fbIm = ImLine(fi, fq, sr);
                string txIm = ImLine(ti, tq, sr);
                // The correction is really applied only when the TX stream itself carries the pre-distortion products
                // (IM3 of the sent signal above -100 dBc). WDSP switches it on and off while it recalculates.
                bool corrected = ParseWorstIm3(txIm) > -100.0;
                imMeasN++;
                if (corrected) { imAfter = fbIm; imAfterN++; imEverApplied = true; }
                else if (!imEverApplied) { imBefore = fbIm; imBeforeN++; }
                else { imOffAfter = fbIm; imOffAfterN++; }
                Log("PS: IM meter [correction " + (corrected ? "ON" : "off") + "] | feedback seen by PS: " + fbIm + " | TX sent (aligned): " + txIm +
                    (testDist > 0 ? " | TESTDIST=" + testDist.ToString("F2", CultureInfo.InvariantCulture) : ""));
            }
            catch (Exception ex) { Log("PS: IM meter error: " + ex.Message); }
            try
            {
                Log("PS: LINES (Hz/dBc, strongest first) | TX sent: " + PeakList(ti, tq, sr, 12) + " | feedback seen by PS: " + PeakList(fi, fq, sr, 12));
                Log("PS: LINES of the TX SOURCE (input to the DSP, real signal so each line shows as +f and -f) | " + PeakList(src, new float[src.Length], sr, 14));
            }
            catch (Exception ex) { Log("PS: lines error: " + ex.Message); }
        }

        // Leftover delay (samples, + = RX1 later) after integer alignment, from the phase
        // difference between the two strongest TX lines. Returns 0 when it cannot be measured.
        private static double FracDelay(float[] ti, float[] tq, float[] ri, float[] rq, int d, int sr)
        {
            resultFracBroad = false;
            try
            {
                int m = 16384, start = 4000;
                if (start + m + d > ti.Length) return 0.0;
                double[] tR = new double[m], tI = new double[m], rR = new double[m], rI = new double[m];
                for (int k = 0; k < m; k++)
                {
                    double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (m - 1));
                    tR[k] = ti[start + k] * w; tI[k] = tq[start + k] * w;
                    rR[k] = ri[start + k + d] * w; rI[k] = rq[start + k + d] * w;
                }
                Fft(tR, tI, false); Fft(rR, rI, false);
                double[] pw = new double[m];
                for (int k = 0; k < m; k++) pw[k] = tR[k] * tR[k] + tI[k] * tI[k];
                double df = (double)sr / m;
                int sep = Math.Max(2, (int)(150.0 / df));
                int b1 = 0; for (int k = 0; k < m; k++) if (pw[k] > pw[b1]) b1 = k;
                resultFracBroad = false;
                {
                    // Broadband signal (voice / noise): coherent search for the leftover delay over all significant bins.
                    // A two-tone is periodic and cannot give a trustworthy sub-sample delay this way, so it falls through.
                    double thr = 1e-4 * pw[b1];
                    int cnt = 0;
                    for (int k = 0; k < m; k++) { int s0 = k > m / 2 ? k - m : k; if (Math.Abs(s0 * df) <= 6000.0 && pw[k] > thr) cnt++; }
                    if (cnt >= 40)
                    {
                        double[] fr = new double[cnt], xr = new double[cnt], xi = new double[cnt];
                        int q = 0;
                        for (int k = 0; k < m; k++)
                        {
                            int s0 = k > m / 2 ? k - m : k;
                            if (Math.Abs(s0 * df) > 6000.0 || pw[k] <= thr) continue;
                            double a = rR[k] * tR[k] + rI[k] * tI[k], b = rI[k] * tR[k] - rR[k] * tI[k];
                            double mgn = Math.Sqrt(a * a + b * b); if (mgn <= 0) mgn = 1e-30;
                            fr[q] = s0 * df; xr[q] = a / mgn * Math.Sqrt(pw[k]); xi[q] = b / mgn * Math.Sqrt(pw[k]); q++;
                        }
                        double bestTau = 0, bestV = -1, prevV = 0, nextV = 0;
                        int nSteps = 601; double[] v = new double[nSteps];
                        for (int it = 0; it < nSteps; it++)
                        {
                            double tau = -6.0 + 0.02 * it, sr_ = 0, si_ = 0;
                            double w0 = 2.0 * Math.PI * tau / sr;
                            for (int j = 0; j < q; j++)
                            {
                                double ph = fr[j] * w0, c = Math.Cos(ph), sn = Math.Sin(ph);
                                sr_ += xr[j] * c - xi[j] * sn; si_ += xr[j] * sn + xi[j] * c;
                            }
                            v[it] = Math.Sqrt(sr_ * sr_ + si_ * si_);
                            if (v[it] > bestV) { bestV = v[it]; bestTau = tau; }
                        }
                        double tot = 0; for (int j = 0; j < q; j++) tot += Math.Sqrt(xr[j] * xr[j] + xi[j] * xi[j]);
                        double coh = tot > 0 ? bestV / tot : 0;
                        Log("PS: fine delay (broadband, " + q + " bins): " + bestTau.ToString("F2", CultureInfo.InvariantCulture) +
                            " samples (positive = feedback later than the integer alignment), coherence " + coh.ToString("F2", CultureInfo.InvariantCulture));
                        if (coh >= 0.6 && Math.Abs(bestTau) < 5.9) { resultFracBroad = true; return bestTau; }
                        return 0.0;
                    }
                }
                int b2 = -1; double v2 = -1;
                for (int k = 0; k < m; k++)
                {
                    int dd = Math.Abs(k - b1); dd = Math.Min(dd, m - dd);
                    if (dd > sep && pw[k] > v2) { v2 = pw[k]; b2 = k; }
                }
                if (b2 < 0 || v2 < 0.01 * pw[b1]) return 0.0;      // need two real lines
                // cross spectrum phase at each line
                double x1r = rR[b1] * tR[b1] + rI[b1] * tI[b1], x1i = rI[b1] * tR[b1] - rR[b1] * tI[b1];
                double x2r = rR[b2] * tR[b2] + rI[b2] * tI[b2], x2i = rI[b2] * tR[b2] - rR[b2] * tI[b2];
                double dphi = Math.Atan2(x2i, x2r) - Math.Atan2(x1i, x1r);
                while (dphi > Math.PI) dphi -= 2 * Math.PI;
                while (dphi < -Math.PI) dphi += 2 * Math.PI;
                int s1 = b1 > m / 2 ? b1 - m : b1, s2 = b2 > m / 2 ? b2 - m : b2;
                double df12 = (s2 - s1) * df;                       // Hz, signed
                if (Math.Abs(df12) < 100.0) return 0.0;
                double tauSamples = -dphi * sr / (2.0 * Math.PI * df12);
                Log("PS: fractional delay: lines " + (s1 * df).ToString("F0", CultureInfo.InvariantCulture) + "/" + (s2 * df).ToString("F0", CultureInfo.InvariantCulture) +
                    " Hz, residual " + tauSamples.ToString("F3", CultureInfo.InvariantCulture) + " samples (positive = feedback later than the integer alignment)");
                if (Math.Abs(tauSamples) > 20.0) return 0.0;
                return tauSamples;
            }
            catch { return 0.0; }
        }

        // Frequency offset (Hz) of the RX1 spectrum relative to the TX spectrum, searched over +/-40 kHz.
        // Returns NaN if nothing lines up.
        private static double EstimateOffset(float[] ti, float[] tq, float[] ri, float[] rq, int sr)
        {
            int n = ti.Length; // power of two (32768)
            double[] tR = new double[n], tI = new double[n], rR = new double[n], rI = new double[n];
            for (int k = 0; k < n; k++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * k / (n - 1));
                tR[k] = ti[k] * w; tI[k] = tq[k] * w; rR[k] = ri[k] * w; rI[k] = rq[k] * w;
            }
            Fft(tR, tI, false); Fft(rR, rI, false);
            double[] tp = new double[n], rp = new double[n];
            for (int k = 0; k < n; k++) { tp[k] = tR[k] * tR[k] + tI[k] * tI[k]; rp[k] = rR[k] * rR[k] + rI[k] * rI[k]; }
            double df = (double)sr / n;
            int tBins = (int)(6000.0 / df);         // TX occupies roughly +/-6 kHz around baseband 0
            int maxShift = (int)(40000.0 / df);
            double best = -1, second = -1; int bestS = 0;
            double[] cc = new double[2 * maxShift + 1];
            for (int s = -maxShift; s <= maxShift; s++)
            {
                double acc = 0;
                for (int k = -tBins; k <= tBins; k++)
                {
                    int a = (k + n) % n, b = ((k + s) % n + n) % n;
                    acc += tp[a] * rp[b];
                }
                cc[s + maxShift] = acc;
                if (acc > best) { best = acc; bestS = s; }
            }
            if (!(best > 0)) return Double.NaN;
            // sharpness: compare with the best value at least 500 Hz away
            int excl = (int)(500.0 / df);
            for (int s = -maxShift; s <= maxShift; s++)
                if (Math.Abs(s - bestS) > excl && cc[s + maxShift] > second) second = cc[s + maxShift];
            double shift = bestS;
            int i0 = bestS + maxShift;
            if (i0 > 0 && i0 < cc.Length - 1)
            {
                double y0 = cc[i0 - 1], y1 = cc[i0], y2 = cc[i0 + 1];
                double den = y0 - 2 * y1 + y2;
                if (den != 0) shift += 0.5 * (y0 - y2) / den;
            }
            Log("PS: spectral match peak/second = " + (second > 0 ? (best / second).ToString("F1", CultureInfo.InvariantCulture) : "inf"));
            return shift * df;
        }

        // Rough delay from the smoothed envelopes (uses the key-down power ramp, which is not periodic).
        private static int CoarseFromEnvelope(float[] ti, float[] tq, float[] ri, float[] rq)
        {
            const int D = 16;
            int m = ti.Length / D;
            double[] et = new double[m], er = new double[m];
            for (int i = 0; i < m; i++)
            {
                double a = 0, b = 0;
                for (int k = 0; k < D; k++)
                {
                    int j = i * D + k;
                    a += Math.Sqrt(ti[j] * (double)ti[j] + tq[j] * (double)tq[j]);
                    b += Math.Sqrt(ri[j] * (double)ri[j] + rq[j] * (double)rq[j]);
                }
                et[i] = a / D; er[i] = b / D;
            }
            double mt = 0, mr = 0;
            for (int i = 0; i < m; i++) { mt += et[i]; mr += er[i]; }
            mt /= m; mr /= m;
            int bestLag = 0; double bestV = double.MinValue;
            for (int lag = 0; lag <= MaxLag / D && lag < m / 2; lag++)
            {
                double s = 0;
                for (int i = 0; i + lag < m; i++) s += (et[i] - mt) * (er[i + lag] - mr);
                if (s > bestV) { bestV = s; bestLag = lag; }
            }
            return bestLag * D;
        }

        // In-place radix-2 FFT (inverse = conjugate twiddles, scaled by 1/n).
        private static void Fft(double[] re, double[] im, bool inverse)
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
                double ang = (inverse ? 2.0 : -2.0) * Math.PI / len;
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
            if (inverse)
            {
                double s = 1.0 / n;
                for (int i = 0; i < n; i++) { re[i] *= s; im[i] *= s; }
            }
        }

        private static double ReadRxOsc(Console c)
        {
            try { return c.dsp.GetDSPRX(0, 0).RXOsc; } catch { return 0.0; }
        }

        private static string CorrFileName(Console c)
        {
            string tag = "default";
            try { tag = ((int)Math.Round(c.VFOAFreq)).ToString(CultureInfo.InvariantCulture) + "MHz"; } catch { }
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PScorr_" + tag + ".bin");
        }

        private static string Db(double lin)
        {
            if (lin <= 1e-12) return "-inf";
            return (20.0 * Math.Log10(lin)).ToString("F1", CultureInfo.InvariantCulture);
        }

        private static void Log(string text)
        {
            Debug.WriteLine(text);
            try
            {
                lock (logLock)
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PureSignal.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + Environment.NewLine);
            }
            catch { }
        }

        private static bool EnvFlag(string name)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static double EnvDouble(string name, double dflt)
        {
            double r;
            string v = Environment.GetEnvironmentVariable(name);
            if (v != null && Double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out r)) return r;
            return dflt;
        }

        private static bool IsEnabled()
        {
            if (EnvFlag("POWERSDR_WDSP_PS")) return true;
            return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ENABLE_PS.txt"));
        }
    }
}
