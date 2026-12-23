//=================================================================
// Setup.PureSignal.cs
// Adds a "PureSignal" tab to Setup (right after the Transmit tab), built in code
// so that setup.Designer.cs does not have to change.
//
// Database: the controls follow the Setup naming rules so SaveOptions/GetOptions
// store them automatically: chk... = CheckBoxTS, ud... = NumericUpDownTS.
// The test-distortion box is named nud... on purpose: GetOptions ignores names
// that do not start with chk/ud/rad/..., so it is never restored and always starts at 0.
//
// ONE LINE must be added to setup.cs: call InitPureSignalTab(); just before the first
// GetOptions(); in the Setup constructor (around line 191), so the tab exists when the
// saved values are restored. See the notes delivered with this file.
//=================================================================

using System;
using System.Drawing;
using System.Windows.Forms;

namespace PowerSDR
{
    public partial class Setup
    {
        private TabPage tpPureSignal;
        private GroupBoxTS grpPSMain, grpPSAdv, grpPSTest;
        private CheckBoxTS chkPSEnable, chkPSAutoFDX, chkPSSingleCal, chkPSRestore, chkPSWdspTx, chkPSExternal;
        private NumericUpDownTS udPSStartSeq, udPSHwPeak, udPSAmpDelay, udPSDelayManual, nudPSTestDist;
        private LabelTS lblPSStatus, lblPSStartSeq, lblPSHwPeak, lblPSAmpDelay, lblPSDelayManual, lblPSTestDist;
        private System.Windows.Forms.Timer tmrPSStatus;
        private bool psBuilt;
        private NumericUpDownTS nudPS2Freq1, nudPS2Freq2, nudPS2Power;
        private LabelTS lblPS2Freq1, lblPS2Freq2, lblPS2Power;
        private Button btnPS2Tone;
        private bool psSync;
        private PictureBox picPSSpec;
        private CheckBoxTS chkPSShowCurve;
        private int psCurveStampSeen = -1;
        private int psSpecStampSeen = -1;

        private LabelTS PSLabel(string name, string text, int x, int y, int w, int h)
        {
            LabelTS l = new LabelTS();
            l.Image = null;
            l.Name = name;
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            return l;
        }

        private NumericUpDownTS PSNumeric(string name, int x, int y, int w, int decimals, decimal inc, decimal min, decimal max, decimal value)
        {
            NumericUpDownTS n = new NumericUpDownTS();
            ((System.ComponentModel.ISupportInitialize)(n)).BeginInit();
            n.Name = name;
            n.Location = new Point(x, y);
            n.Size = new Size(w, 20);
            n.DecimalPlaces = decimals;
            n.Increment = inc;
            n.Minimum = min;
            n.Maximum = max;
            n.Value = value;
            ((System.ComponentModel.ISupportInitialize)(n)).EndInit();
            return n;
        }

        private CheckBoxTS PSCheck(string name, string text, int x, int y, int w)
        {
            CheckBoxTS c = new CheckBoxTS();
            c.Image = null;
            c.Name = name;
            c.Text = text;
            c.Location = new Point(x, y);
            c.Size = new Size(w, 22);
            return c;
        }

        /// <summary>Builds the PureSignal tab. Call once, before GetOptions() in the constructor.</summary>
        private void InitPureSignalTab()
        {
            if (psBuilt) return;
            psBuilt = true;

            tpPureSignal = new TabPage();
            tpPureSignal.Name = "tpPureSignal";
            tpPureSignal.Text = "PureSignal";
            tpPureSignal.UseVisualStyleBackColor = true;

            // ---- main ----   (the whole tab has to fit in about 340 pixels of height)
            grpPSMain = new GroupBoxTS();
            grpPSMain.Name = "grpPSMain";
            grpPSMain.Text = "PureSignal (WDSP)";
            grpPSMain.Location = new Point(8, 0);
            grpPSMain.Size = new Size(568, 76);

            chkPSWdspTx = PSCheck("chkPSWdspTx", "Use WDSP for transmit", 16, 12, 170);
            chkPSWdspTx.Checked = WdspTransmitter.Requested;     // ENABLE_WDSP_TX.txt (old way) sets the first value
            toolTip1.SetToolTip(chkPSWdspTx, "Transmit with WDSP instead of DttSP (SSB, DSB, AM, SAM, FM, DIG). CW, SPEC and DRM always use DttSP. Needed for PureSignal. Cannot be changed while transmitting.");

            chkPSEnable = PSCheck("chkPSEnable", "Enable PureSignal", 190, 12, 140);
            chkPSEnable.Checked = PureSignal.On;      // ENABLE_PS.txt / POWERSDR_WDSP_PS sets the starting value
            toolTip1.SetToolTip(chkPSEnable, "Needs: WDSP TX active (ENABLE_WDSP_TX.txt), Full Duplex ON (red), SSB/DIG/DSB mode, and a feedback signal into RX1.");

            chkPSAutoFDX = PSCheck("chkPSAutoFDX", "Full Duplex only while transmitting", 340, 12, 225);
            chkPSAutoFDX.Checked = true;
            toolTip1.SetToolTip(chkPSAutoFDX, "PureSignal needs RX1 running while transmitting. Ticked = the radio's Full Duplex is switched on at key-down and back to the console setting at key-up, so receiving, VFO B and the TX frequency behave normally and you do not hear yourself. Unticked = you must click the console Full Duplex button yourself.");

            chkPSExternal = PSCheck("chkPSExternal", "Feedback from an external coupler on RX1 IN (unticked = the radio's own sampler)", 16, 33, 540);
            chkPSExternal.Checked = false;
            toolTip1.SetToolTip(chkPSExternal, "Unticked (internal): PureSignal uses the radio's own -80 dBc sample of its 100 W PA output; the RX1 loop is switched off while PureSignal transmits. Ticked (external): the RX1 loop is switched on while transmitting so RX1 listens to the RX1 IN BNC, where your coupler + attenuator + limiter must arrive (about -30 dBm at full power). Do not leave the RX1 OUT cable connected to RX1 IN in this mode: the radio's own sample also leaves through RX1 OUT and would add to the coupler signal. The RX1 preamp is switched off during PureSignal transmissions and restored afterwards. Not changeable while transmitting.");

            lblPSStatus = PSLabel("lblPSStatus", "PureSignal off", 16, 57, 540, 16);
            toolTip1.SetToolTip(lblPSStatus, "Feedback = RX1 raw I/Q while transmitting. Use a dummy load and low drive for the first tests. Never connect a coupler directly to RX1 IN (use attenuation: about -25 dBm at full power).");

            grpPSMain.Controls.Add(chkPSWdspTx);
            grpPSMain.Controls.Add(chkPSEnable);
            grpPSMain.Controls.Add(chkPSAutoFDX);
            grpPSMain.Controls.Add(chkPSExternal);
            grpPSMain.Controls.Add(lblPSStatus);

            // ---- two-tone test and virtual amplifier ----
            // These drive the existing controls of the Test tab (chekTestIMD, udTestIMDFreq1/2, udTestIMDPower),
            // so nothing is duplicated in the database. Named nud.../btn... so they are not saved by themselves.
            grpPSTest = new GroupBoxTS();
            grpPSTest.Name = "grpPSTest";
            grpPSTest.Text = "Two-tone test";
            grpPSTest.Location = new Point(8, 78);
            grpPSTest.Size = new Size(568, 62);

            lblPS2Freq1 = PSLabel("lblPS2Freq1", "Tone 1 Hz:", 12, 17, 60, 16);
            nudPS2Freq1 = PSNumeric("nudPS2Freq1", 74, 14, 56, 0, 1, udTestIMDFreq1.Minimum, udTestIMDFreq1.Maximum, udTestIMDFreq1.Value);
            lblPS2Freq2 = PSLabel("lblPS2Freq2", "Tone 2 Hz:", 140, 17, 60, 16);
            nudPS2Freq2 = PSNumeric("nudPS2Freq2", 202, 14, 56, 0, 1, udTestIMDFreq2.Minimum, udTestIMDFreq2.Maximum, udTestIMDFreq2.Value);
            lblPS2Power = PSLabel("lblPS2Power", "Drive:", 268, 17, 40, 16);
            nudPS2Power = PSNumeric("nudPS2Power", 310, 14, 50, 0, 1, udTestIMDPower.Minimum, udTestIMDPower.Maximum, udTestIMDPower.Value);
            btnPS2Tone = new Button();
            btnPS2Tone.Name = "btnPS2Tone";
            btnPS2Tone.Text = "Start two-tone";
            btnPS2Tone.Location = new Point(378, 12);
            btnPS2Tone.Size = new Size(176, 24);
            toolTip1.SetToolTip(btnPS2Tone, "Same as the two-tone test on the Test tab: keys the transmitter (use a dummy load). Click again to stop. Change tones or drive while stopped.");
            toolTip1.SetToolTip(nudPS2Power, "Drive (PWR) used by the two-tone test. Start with 4 on a dummy load.");

            lblPSTestDist = PSLabel("lblPSTestDist", "Virtual amplifier: compress the transmitted signal (test only, 0 = off, never saved):", 12, 42, 390, 16);
            nudPSTestDist = PSNumeric("nudPSTestDist", 408, 39, 60, 2, 0.05M, 0, 0.6M, 0);
            toolTip1.SetToolTip(nudPSTestDist, "Virtual amplifier for testing on a dummy load: compresses the TX signal sent to the radio (0.3 = 30% gain loss at full scale), so the radio really transmits distortion and PS can clean it up. Starts at 0 every run; set it back to 0 for normal use.");

            grpPSTest.Controls.Add(lblPS2Freq1);
            grpPSTest.Controls.Add(nudPS2Freq1);
            grpPSTest.Controls.Add(lblPS2Freq2);
            grpPSTest.Controls.Add(nudPS2Freq2);
            grpPSTest.Controls.Add(lblPS2Power);
            grpPSTest.Controls.Add(nudPS2Power);
            grpPSTest.Controls.Add(btnPS2Tone);
            grpPSTest.Controls.Add(lblPSTestDist);
            grpPSTest.Controls.Add(nudPSTestDist);

            // ---- calibration ----
            grpPSAdv = new GroupBoxTS();
            grpPSAdv.Name = "grpPSAdv";
            grpPSAdv.Text = "Calibration";
            grpPSAdv.Location = new Point(8, 142);
            grpPSAdv.Size = new Size(568, 84);

            lblPSStartSeq = PSLabel("lblPSStartSeq", "Start-up sequence (0 = rotate, 1-6):", 16, 17, 190, 16);
            udPSStartSeq = PSNumeric("udPSStartSeq", 210, 14, 56, 0, 1, 0, 6, 2);
            lblPSHwPeak = PSLabel("lblPSHwPeak", "Amp saturation (0 = auto 1.0):", 16, 41, 190, 16);
            udPSHwPeak = PSNumeric("udPSHwPeak", 210, 38, 56, 2, 0.05M, 0, 1, 0);
            lblPSAmpDelay = PSLabel("lblPSAmpDelay", "Amplifier delay, ns:", 16, 65, 190, 16);
            udPSAmpDelay = PSNumeric("udPSAmpDelay", 210, 62, 56, 0, 10, 0, 2000, 0);
            lblPSDelayManual = PSLabel("lblPSDelayManual", "TX to RX1 delay, samples (-1 = auto):", 284, 17, 200, 16);
            udPSDelayManual = PSNumeric("udPSDelayManual", 490, 14, 64, 0, 1, -1, 8000, -1);
            chkPSSingleCal = PSCheck("chkPSSingleCal", "Single calibration, then hold", 284, 38, 270);
            chkPSRestore = PSCheck("chkPSRestore", "Restore saved correction at key-down", 284, 60, 270);

            toolTip1.SetToolTip(udPSStartSeq, "Engine start-up sequence. 2 is the default; 4 = continuous recalculation; 5 = recalculate until 4 good calculations, then hold (best so far); 6 = NO calibration: apply the correction saved by an earlier run on this band (calibrate with a two-tone and sequence 5, then talk with 6); 0 tries 1, 2, 3 on successive key-downs (for testing).");
            toolTip1.SetToolTip(udPSHwPeak, "TX amplitude at which the amplifier saturates, 0.2..1.0. 0 = automatic (1.0, full TX scale).");
            toolTip1.SetToolTip(udPSAmpDelay, "Extra amplifier delay passed to WDSP, in nanoseconds.");
            toolTip1.SetToolTip(udPSDelayManual, "-1 measures the TX to RX1 loop delay automatically at each key-down (recommended).");
            toolTip1.SetToolTip(chkPSSingleCal, "Off = keep calibrating while transmitting. On = one calibration, then hold the correction.");
            toolTip1.SetToolTip(chkPSRestore, "Reload the correction saved for this frequency (PScorr_*.bin next to the program).");

            grpPSAdv.Controls.Add(lblPSStartSeq);
            grpPSAdv.Controls.Add(udPSStartSeq);
            grpPSAdv.Controls.Add(lblPSHwPeak);
            grpPSAdv.Controls.Add(udPSHwPeak);
            grpPSAdv.Controls.Add(lblPSAmpDelay);
            grpPSAdv.Controls.Add(udPSAmpDelay);
            grpPSAdv.Controls.Add(lblPSDelayManual);
            grpPSAdv.Controls.Add(udPSDelayManual);
            grpPSAdv.Controls.Add(chkPSSingleCal);
            grpPSAdv.Controls.Add(chkPSRestore);

            tpPureSignal.Controls.Add(grpPSMain);
            tpPureSignal.Controls.Add(grpPSTest);
            tpPureSignal.Controls.Add(grpPSAdv);

            picPSSpec = new PictureBox();
            picPSSpec.Name = "picPSSpec";
            picPSSpec.Location = new Point(8, 250);
            picPSSpec.Size = new Size(568, 84);
            picPSSpec.BackColor = Color.Black;
            picPSSpec.Paint += new PaintEventHandler(picPSSpec_Paint);
            tpPureSignal.Controls.Add(picPSSpec);
            chkPSShowCurve = PSCheck("chkPSShowCurve", "Show the correction curve (gain / phase) instead of the spectrum", 12, 228, 460);
            chkPSShowCurve.Size = new Size(460, 20);
            chkPSShowCurve.CheckedChanged += delegate(object s, EventArgs e) { picPSSpec.Invalidate(); };
            toolTip1.SetToolTip(chkPSShowCurve, "Shows how much correction PureSignal applies at each TX level. A flat line at 0 dB / 0 deg means the amplifier needed no correction.");
            tpPureSignal.Controls.Add(chkPSShowCurve);

            // right after the Transmit tab
            // TabPages.Insert silently does nothing before the control's handle exists (we are in the
            // constructor), so use the same helper the rest of Setup uses for tpExtCtrl.
            int at = tcSetup.TabPages.IndexOf(tpTransmit);
            try { Common.TabControlInsert(tcSetup, tpPureSignal, at < 0 ? tcSetup.TabPages.Count : at + 1); }
            catch { }
            if (!tcSetup.TabPages.Contains(tpPureSignal)) tcSetup.TabPages.Add(tpPureSignal);

            // event handlers (values restored by GetOptions() also pass through these)
            chkPSWdspTx.CheckedChanged += new EventHandler(chkPSWdspTx_CheckedChanged);
            chkPSEnable.CheckedChanged += new EventHandler(chkPSEnable_CheckedChanged);
            chkPSAutoFDX.CheckedChanged += new EventHandler(chkPSAutoFDX_CheckedChanged);
            chkPSExternal.CheckedChanged += delegate(object s, EventArgs e) { PureSignal.ExternalFb = chkPSExternal.Checked; };
            chkPSSingleCal.CheckedChanged += new EventHandler(chkPSSingleCal_CheckedChanged);
            chkPSRestore.CheckedChanged += new EventHandler(chkPSRestore_CheckedChanged);
            udPSStartSeq.ValueChanged += new EventHandler(udPSStartSeq_ValueChanged);
            udPSHwPeak.ValueChanged += new EventHandler(udPSHwPeak_ValueChanged);
            udPSAmpDelay.ValueChanged += new EventHandler(udPSAmpDelay_ValueChanged);
            udPSDelayManual.ValueChanged += new EventHandler(udPSDelayManual_ValueChanged);
            nudPSTestDist.ValueChanged += new EventHandler(nudPSTestDist_ValueChanged);
            nudPS2Freq1.ValueChanged += new EventHandler(nudPS2_ValueChanged);
            nudPS2Freq2.ValueChanged += new EventHandler(nudPS2_ValueChanged);
            nudPS2Power.ValueChanged += new EventHandler(nudPS2_ValueChanged);
            btnPS2Tone.Click += new EventHandler(btnPS2Tone_Click);

            tmrPSStatus = new System.Windows.Forms.Timer();
            tmrPSStatus.Interval = 500;
            tmrPSStatus.Tick += new EventHandler(tmrPSStatus_Tick);
            tmrPSStatus.Start();
        }

        private void tmrPSStatus_Tick(object sender, EventArgs e)
        {
            // Two-tone safety net (the Test tab's own handler only resets the TX source when its checkbox is unticked):
            //  - the two-tone was started, then the radio was un-keyed another way (MOX button, spacebar, etc.):
            //    untick it, which restores the microphone source and the Drive setting;
            //  - the checkbox is off but the TX source was left on two-tone: put the microphone back.
            try
            {
                if (console != null && chekTestIMD != null)
                {
                    if (chekTestIMD.Checked && !console.MOX)
                        chekTestIMD.Checked = false;
                    else if (!chekTestIMD.Checked && !console.MOX && Audio.TXInputSignal == Audio.SignalSource.SINE_TWO_TONE)
                    {
                        Audio.TXInputSignal = Audio.SignalSource.RADIO;
                        Audio.two_tone = false;
                    }
                }
            }
            catch { }
            // The Test tab's two-tone stop code sets Audio.MOX = false BEFORE console.MOX = false. With "TX limit slew" on,
            // console.MOX = false arms Audio.Ramp, but the audio callback only finishes the ramp while MOX is still on,
            // so Ramp stays armed and the NEXT key-down is cut off after the 5 ms ramp (about 1000 samples).
            try
            {
                if (console != null && !console.MOX && Audio.Ramp) Audio.Ramp = false;
            }
            catch { }
            try { if (console != null) PureSignal.MonitorOn = console.MON; } catch { }
            try { ApplyPSModelRestrictions(); } catch { }
            // Full Duplex: apply the tick box once at program start, and keep it on while PureSignal is enabled
            // (never changed during a transmission).
            try { if (chkPSExternal != null && !(console != null && console.MOX)) PureSignal.ExternalFb = chkPSExternal.Checked && (console == null || console.CurrentModel == Model.FLEX5000); }
            catch { }
            try { if (chkPSAutoFDX != null) PureSignal.TxOnlyFdx = chkPSAutoFDX.Checked && (console == null || console.CurrentModel == Model.FLEX5000); }
            catch { }
            try
            {
                if (tpPureSignal == null || tcSetup.SelectedTab != tpPureSignal) return;
                lblPSStatus.Text = PureSignal.Status;
                SyncTwoTone();
                if (picPSSpec != null && PureSignal.SpecStamp != psSpecStampSeen) { psSpecStampSeen = PureSignal.SpecStamp; picPSSpec.Invalidate(); }
                if (picPSSpec != null && PureSignal.CurveStamp != psCurveStampSeen) { psCurveStampSeen = PureSignal.CurveStamp; if (chkPSShowCurve.Checked) picPSSpec.Invalidate(); }
            }
            catch { }
        }

        // Spectrum of the TX reference (yellow) and the feedback from RX1 (cyan), each in dB relative to its own peak.
        private void picPSSpec_Paint(object sender, PaintEventArgs e)
        {
            try
            {
                Graphics g = e.Graphics;
                int w = picPSSpec.ClientSize.Width, h = picPSSpec.ClientSize.Height;
                if (chkPSShowCurve != null && chkPSShowCurve.Checked) { PaintPSCurve(g, w, h); return; }
                int top = 6, bot = h - 18;
                g.Clear(Color.Black);
                using (Pen grid = new Pen(Color.FromArgb(70, 70, 70)))
                using (Font f = new Font("Arial", 7f))
                using (Brush tb = new SolidBrush(Color.Silver))
                {
                    for (int db = 0; db >= -100; db -= 20)
                    {
                        float y = top + (bot - top) * (-db) / 100f;
                        g.DrawLine(grid, 0, y, w, y);
                        g.DrawString(db + " dB", f, tb, 2, y - 10);
                    }
                    float span = (float)PureSignal.SpecSpanHz;
                    for (int hz = -(int)span; hz <= (int)span; hz += 2000)
                    {
                        float x = (hz + span) / (2f * span) * (w - 1);
                        g.DrawLine(grid, x, top, x, bot);
                        g.DrawString((hz / 1000) + " kHz", f, tb, Math.Min(x + 1, w - 34), bot + 2);
                    }
                    float[] st = PureSignal.SpecTx, sf = PureSignal.SpecFb;
                    int nb = Math.Min(st.Length, sf.Length);
                    if (nb < 2) return;
                    PointF[] pt = new PointF[nb], pf = new PointF[nb];
                    for (int j = 0; j < nb; j++)
                    {
                        float x = j * (w - 1) / (float)(nb - 1);
                        float a = Math.Max(-100f, Math.Min(0f, st[j])), b = Math.Max(-100f, Math.Min(0f, sf[j]));
                        pt[j] = new PointF(x, top + (bot - top) * (-a) / 100f);
                        pf[j] = new PointF(x, top + (bot - top) * (-b) / 100f);
                    }
                    using (Pen p1 = new Pen(Color.Gold, 1f)) g.DrawLines(p1, pt);
                    using (Pen p2 = new Pen(Color.Cyan, 1.5f)) g.DrawLines(p2, pf);
                    g.DrawString("yellow: TX sent (corrected)   cyan: feedback from RX1 (what the amplifier produced)", f, tb, 70, 1);
                }
            }
            catch { }
        }

        // Correction curve: gain in dB (gold, left scale) and phase in degrees (cyan, right scale) against TX amplitude 0..1.
        private void PaintPSCurve(Graphics g, int w, int h)
        {
            g.Clear(Color.Black);
            int top = 14, bot = h - 16, left = 40, right = w - 44;
            float[] cx = PureSignal.CurveX, cg = PureSignal.CurveGain, cp = PureSignal.CurvePhase;
            using (Pen grid = new Pen(Color.FromArgb(70, 70, 70)))
            using (Font f = new Font("Arial", 7f))
            using (Brush tb = new SolidBrush(Color.Silver))
            {
                if (cx == null || cg == null || cp == null || cx.Length < 2)
                {
                    g.DrawString("No correction curve yet. Run the two-tone with start-up sequence 5 until it says CORRECTING,\nthen stop it. Sequence 6 shows the curve saved with the correction file.", f, tb, 10, 30);
                    return;
                }
                double gmax = 3, pmax = 5;
                for (int i = 0; i < cx.Length; i++) { gmax = Math.Max(gmax, Math.Abs(cg[i])); pmax = Math.Max(pmax, Math.Abs(cp[i])); }
                gmax = Math.Ceiling(gmax); pmax = Math.Ceiling(pmax);
                float mid = (top + bot) / 2f, half = (bot - top) / 2f;
                g.DrawLine(grid, left, mid, right, mid);
                g.DrawLine(grid, left, top, right, top);
                g.DrawLine(grid, left, bot, right, bot);
                for (int k = 0; k <= 10; k += 2)
                {
                    float x = left + (right - left) * k / 10f;
                    g.DrawLine(grid, x, top, x, bot);
                    g.DrawString((k / 10.0).ToString("0.0"), f, tb, x - 8, bot + 2);
                }
                g.DrawString("+" + gmax + " dB", f, Brushes.Gold, 1, top - 3);
                g.DrawString("0", f, Brushes.Gold, 24, mid - 6);
                g.DrawString("-" + gmax, f, Brushes.Gold, 1, bot - 9);
                g.DrawString("+" + pmax + " deg", f, Brushes.Cyan, right + 2, top - 3);
                g.DrawString("-" + pmax, f, Brushes.Cyan, right + 2, bot - 9);
                PointF[] a = new PointF[cx.Length], b = new PointF[cx.Length];
                for (int i = 0; i < cx.Length; i++)
                {
                    float x = left + (right - left) * Math.Max(0f, Math.Min(1f, cx[i]));
                    a[i] = new PointF(x, mid - (float)(cg[i] / gmax) * half);
                    b[i] = new PointF(x, mid - (float)(cp[i] / pmax) * half);
                }
                using (Pen p1 = new Pen(Color.Gold, 1.5f)) g.DrawLines(p1, a);
                using (Pen p2 = new Pen(Color.Cyan, 1.5f)) g.DrawLines(p2, b);
                g.DrawString("gold: gain correction (dB)   cyan: phase correction (deg)   x: TX amplitude (1.0 = full scale)   [" + PureSignal.CurveNote + "]", f, tb, 4, 1);
            }
        }

        // Copy the Test-tab values into our boxes (when we are not editing them) and show the running state.
        private void SyncTwoTone()
        {
            if (psSync) return;
            psSync = true;
            try
            {
                if (!nudPS2Freq1.Focused && nudPS2Freq1.Value != udTestIMDFreq1.Value) nudPS2Freq1.Value = udTestIMDFreq1.Value;
                if (!nudPS2Freq2.Focused && nudPS2Freq2.Value != udTestIMDFreq2.Value) nudPS2Freq2.Value = udTestIMDFreq2.Value;
                if (!nudPS2Power.Focused && nudPS2Power.Value != udTestIMDPower.Value) nudPS2Power.Value = udTestIMDPower.Value;
                bool on = chekTestIMD.Checked;
                btnPS2Tone.Text = on ? "STOP two-tone (transmitting)" : "Start two-tone";
                btnPS2Tone.BackColor = on ? Color.Red : SystemColors.Control;
            }
            catch { }
            finally { psSync = false; }
        }

        private void nudPS2_ValueChanged(object sender, EventArgs e)
        {
            if (psSync) return;
            psSync = true;
            try
            {
                udTestIMDFreq1.Value = nudPS2Freq1.Value;
                udTestIMDFreq2.Value = nudPS2Freq2.Value;
                udTestIMDPower.Value = nudPS2Power.Value;
            }
            catch { }
            finally { psSync = false; }
        }

        private void btnPS2Tone_Click(object sender, EventArgs e)
        {
            try
            {
                nudPS2_ValueChanged(sender, e);                 // make sure the Test tab has our values
                chekTestIMD.Checked = !chekTestIMD.Checked;     // the Test tab's own handler does the rest
                if (!chekTestIMD.Checked) Audio.Ramp = false;   // see tmrPSStatus_Tick: avoids a cut-off at the next key-down
                SyncTwoTone();
            }
            catch { }
        }

        private bool psBusy = false;

        private void chkPSWdspTx_CheckedChanged(object sender, EventArgs e)
        {
            if (psBusy) return;
            try
            {
                psBusy = true;
                bool on = chkPSWdspTx.Checked;
                if (console != null && console.MOX && on != WdspTransmitter.Requested)
                {   // not while transmitting: put the box back
                    chkPSWdspTx.Checked = WdspTransmitter.Requested;
                    return;
                }
                DspBackend.SetWdspTransmit(on);
                if (!on && chkPSEnable.Checked) chkPSEnable.Checked = false;   // PureSignal needs WDSP transmit
            }
            catch { }
            finally { psBusy = false; }
        }

        private void chkPSEnable_CheckedChanged(object sender, EventArgs e)
        {
            PureSignal.On = chkPSEnable.Checked;
            if (chkPSEnable.Checked && !chkPSWdspTx.Checked) chkPSWdspTx.Checked = true;   // PureSignal needs WDSP transmit
        }

        // The Full Duplex tick box really switches Full Duplex (the console button) when the user clicks it.
        // Ignored while the database is being loaded (the PureSignal tab is not the selected tab then).
        private void chkPSAutoFDX_CheckedChanged(object sender, EventArgs e)
        {
            PureSignal.TxOnlyFdx = chkPSAutoFDX.Checked;
        }

        private bool psFdxStartupDone = false;
        private bool psModelApplied = false;
        private Label lblPSModelNote;

        // PureSignal only exists on the Flex-5000A/5000C. WDSP transmit is offered on the 5000 and the 3000
        // (both use the same multi-channel audio path). Other radios (Flex-1500, SDR-1000, SoftRock...) keep DttSP transmit.
        private void ApplyPSModelRestrictions()
        {
            if (psModelApplied || console == null) return;
            psModelApplied = true;
            Model m = console.CurrentModel;
            if (m == Model.FLEX5000) return;
            try
            {
                if (PureSignal.On) PureSignal.On = false;
                chkPSEnable.Checked = false;
                chkPSEnable.Enabled = false;
                chkPSAutoFDX.Enabled = false;
                chkPSExternal.Enabled = false;
                grpPSTest.Visible = false;
                grpPSAdv.Visible = false;
                picPSSpec.Visible = false;
                chkPSShowCurve.Visible = false;
                string note;
                if (m == Model.FLEX3000)
                    note = "PureSignal is not available on the Flex-3000 (no feedback path). WDSP transmit can be used (not yet tested on this radio: if USB comes out as LSB, tell KE9NS).";
                else
                {
                    note = "PureSignal and WDSP transmit are not available for this radio yet (it keeps DttSP transmit).";
                    if (chkPSWdspTx.Checked) chkPSWdspTx.Checked = false;
                    chkPSWdspTx.Enabled = false;
                }
                lblPSModelNote = new Label();
                lblPSModelNote.AutoSize = false;
                lblPSModelNote.Location = new Point(16, 70);
                lblPSModelNote.Size = new Size(540, 60);
                lblPSModelNote.Text = note;
                tpPureSignal.Controls.Add(lblPSModelNote);
                lblPSModelNote.BringToFront();
            }
            catch { }
        }
        private void chkPSSingleCal_CheckedChanged(object sender, EventArgs e) { PureSignal.SingleCal = chkPSSingleCal.Checked; }
        private void chkPSRestore_CheckedChanged(object sender, EventArgs e) { PureSignal.RestoreCorrection = chkPSRestore.Checked; }
        private void udPSStartSeq_ValueChanged(object sender, EventArgs e) { PureSignal.StartSequence = (int)udPSStartSeq.Value; }
        private void udPSHwPeak_ValueChanged(object sender, EventArgs e) { PureSignal.HwPeakManual = (double)udPSHwPeak.Value; }
        private void udPSAmpDelay_ValueChanged(object sender, EventArgs e) { PureSignal.AmpDelayNs = (double)udPSAmpDelay.Value; }
        private void udPSDelayManual_ValueChanged(object sender, EventArgs e) { PureSignal.DelayManualSamples = (int)udPSDelayManual.Value; }
        private void nudPSTestDist_ValueChanged(object sender, EventArgs e) { PureSignal.TestDistortion = (double)nudPSTestDist.Value; }
    }
}
