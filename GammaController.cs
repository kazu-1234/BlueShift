using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace App1
{
    public static class GammaController
    {
        /// <summary>復帰直後などドライバ未準備時の短バックオフ再試行。</summary>
        private static readonly int[] ApplyRetryDelaysMs = { 0, 50, 150, 400 };

        // SetLastError: 調査用の記録で、書き込みに失敗した理由（エラー番号）を残すため。
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool SetDeviceGammaRamp(IntPtr hdc, ref RAMP lpRamp);

        [DllImport("gdi32.dll")]
        private static extern bool GetDeviceGammaRamp(IntPtr hdc, ref RAMP lpRamp);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct RAMP
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Red;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Green;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Blue;
        }

        /// <summary>
        /// 拡大鏡 API（全画面カラーエフェクト）で色をかけるか。false ならガンマ方式だけを使う。
        /// v1.5.1 で false に戻した。カラーエフェクトは DWM の合成でかかるため、合成のあとに重ねる
        /// ハードウェアカーソルには色がかからない（マウスカーソルだけ白いまま）。ガンマは最終出力の
        /// 色の表（LUT）を書き換えるので、カーソルにもかかる（どちらも目視で確認）。
        /// </summary>
        private static readonly bool UseMagnifierColorEffect = false;

        // 色のかけ方を一度だけ決める。UseMagnifierColorEffect が true で拡大鏡 API が使えればそれ、ほかはガンマ。
        private static readonly object BackendGate = new();
        private static bool _backendChosen;
        private static bool _useColorEffect;
        // カラーエフェクトの設定が一度でも成功したら true。一度も成功しないうちに失敗したら、この環境では
        // 拡大鏡 API が使えない（リモートデスクトップ・WOW64 など）とみなしてガンマ方式へ切り替える。
        private static bool _colorEffectSucceeded;

        /// <summary>拡大鏡 API のカラーエフェクトで色をかけるなら true（初回に初期化を試す）。</summary>
        private static bool UseColorEffect()
        {
            lock (BackendGate)
            {
                if (_backendChosen)
                    return _useColorEffect;

                _backendChosen = true;
                // 拡大鏡方式を使わない設定なら初期化もしない（ガンマだけで動かす）。
                _useColorEffect = UseMagnifierColorEffect && ColorEffectController.TryInitialize();
                if (_useColorEffect)
                {
                    // 前の版（ガンマ方式）の色が残っていると、カラーエフェクトと重なって二重にかかる。
                    // 一度だけ恒等に戻す。すでに恒等なら書かない（TrySetAndVerify）ので点滅しない。
                    ApplyRamp(CreateIdentityRamp());
                }

                return _useColorEffect;
            }
        }

        /// <summary>
        /// カラーエフェクトで倍率をかける。今と同じ行列なら書かない（見張り処理が同じ色を何度も書き直すため）。
        /// 一度も成功しないまま失敗したら、ガンマ方式へ切り替えて fallbackRamp を書く。
        /// </summary>
        private static bool ApplyColorEffect(double red, double green, double blue, Func<RAMP> fallbackRamp)
        {
            if (ColorEffectController.IsApplied(red, green, blue))
                return true;

            if (ColorEffectController.TrySet(red, green, blue))
            {
                _colorEffectSucceeded = true;
                return true;
            }

            lock (BackendGate)
            {
                // 一度は成功しているなら一時的な失敗（UI スレッド以外からの呼び出しなど）とみなし、方式は変えない。
                // ここでガンマへ切り替えると、残っているカラーエフェクトとガンマが二重にかかるおそれがある。
                if (_colorEffectSucceeded)
                    return false;

                _useColorEffect = false;
            }

            return ApplyRamp(fallbackRamp());
        }

        /// <summary>色の補正を外す（拡大鏡方式なら倍率 1、ガンマ方式なら標準の線形ランプ）。</summary>
        public static bool ResetGamma()
        {
            if (UseColorEffect())
                return ApplyColorEffect(1, 1, 1, CreateIdentityRamp);

            return ApplyRamp(CreateIdentityRamp());
        }

        public static bool SetGamma(int intensity)
        {
            return SetGamma(new GammaSettings
            {
                Intensity = intensity,
                ColorTemperatureKelvin = GammaSettings.DefaultColorTemperatureKelvin
            });
        }

        public static bool SetGamma(GammaSettings settings)
        {
            settings = settings.Clamp();

            bool hasIntensity = settings.Intensity > 0;
            bool hasTemperatureShift =
                settings.ColorTemperatureKelvin < GammaSettings.DefaultColorTemperatureKelvin;

            if (!hasIntensity && !hasTemperatureShift)
                return ResetGamma();

            if (UseColorEffect())
            {
                var (red, green, blue) = GetChannelFactors(settings);
                return ApplyColorEffect(red, green, blue, () => CreateFilteredRamp(settings));
            }

            return ApplyRamp(CreateFilteredRamp(settings));
        }

        /// <summary>OS や他アプリにより色が戻されていないかを概算で判定する。</summary>
        public static bool IsLikelyApplied(GammaSettings settings)
        {
            settings = settings.Clamp();

            if (UseColorEffect())
            {
                var (red, green, blue) = GetChannelFactors(settings);
                return ColorEffectController.IsApplied(red, green, blue);
            }

            bool shouldApply = settings.Intensity > 0
                || settings.ColorTemperatureKelvin < GammaSettings.DefaultColorTemperatureKelvin;

            var ramps = GetCurrentRamps();
            if (ramps.Count == 0)
                return false;

            // モニターが複数あるときは、全部に載っていて初めて「適用済み」とみなす
            if (!shouldApply)
                return ramps.TrueForAll(IsNearIdentity);

            var expected = CreateFilteredRamp(settings);
            return ramps.TrueForAll(actual => RampsAreSimilar(expected, actual));
        }

        /// <summary>
        /// 各モニターの今のガンマランプを読む。読めたモニターが無いときだけ画面全体の DC で読む。
        /// 画面全体の DC（GetDC(NULL)）はモニターが 2 台以上だと GetDeviceGammaRamp が失敗する環境があり、
        /// それだけに頼ると「載っていない」と誤判定して、同じガンマを何度も強制適用し続けていた。
        /// </summary>
        private static List<RAMP> GetCurrentRamps()
        {
            var ramps = new List<RAMP>();
            foreach (string device in GetDisplayDeviceNames())
            {
                if (TryGetDeviceRamp(device, out var ramp))
                    ramps.Add(ramp);
            }

            if (ramps.Count == 0 && TryGetCurrentRamp(out var screenRamp))
                ramps.Add(screenRamp);

            return ramps;
        }

        private static bool TryGetDeviceRamp(string device, out RAMP ramp)
        {
            ramp = CreateEmptyRamp();
            IntPtr dc = CreateDeviceDC(device);
            if (dc == IntPtr.Zero)
                return false;

            try
            {
                return GetDeviceGammaRamp(dc, ref ramp);
            }
            finally
            {
                DeleteDC(dc);
            }
        }

        private static bool TryGetCurrentRamp(out RAMP ramp)
        {
            ramp = CreateEmptyRamp();
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero)
                return false;

            try
            {
                return GetDeviceGammaRamp(dc, ref ramp);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, dc);
            }
        }

        private static bool IsNearIdentity(RAMP ramp)
        {
            foreach (int index in SampleIndices)
            {
                ushort expected = (ushort)Math.Min(index * 257, 65535);
                if (Math.Abs(ramp.Red[index] - expected) > RampTolerance)
                    return false;
                if (Math.Abs(ramp.Green[index] - expected) > RampTolerance)
                    return false;
                if (Math.Abs(ramp.Blue[index] - expected) > RampTolerance)
                    return false;
            }

            return true;
        }

        private static bool RampsAreSimilar(RAMP expected, RAMP actual)
        {
            foreach (int index in SampleIndices)
            {
                if (Math.Abs(expected.Red[index] - actual.Red[index]) > RampTolerance)
                    return false;
                if (Math.Abs(expected.Green[index] - actual.Green[index]) > RampTolerance)
                    return false;
                if (Math.Abs(expected.Blue[index] - actual.Blue[index]) > RampTolerance)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// 書き込みを省いてよいかの判定。256 段すべてを比べ、差がどれも許容幅以内なら「同じ」とみなす。
        /// 「載っているか」の概算判定（RampsAreSimilar）より厳しくし、遷移の 1 段ぶんの小さな変化も取りこぼさない。
        /// </summary>
        private static bool RampsAreIdentical(RAMP expected, RAMP actual)
        {
            for (int i = 0; i < 256; i++)
            {
                if (Math.Abs(expected.Red[i] - actual.Red[i]) > SkipWriteTolerance)
                    return false;
                if (Math.Abs(expected.Green[i] - actual.Green[i]) > SkipWriteTolerance)
                    return false;
                if (Math.Abs(expected.Blue[i] - actual.Blue[i]) > SkipWriteTolerance)
                    return false;
            }

            return true;
        }

        private static readonly int[] SampleIndices = { 64, 128, 192, 255 };
        private const int RampTolerance = 80;

        /// <summary>
        /// 書き込みを省くときの 1 段あたりの許容差（0〜65535 のうち）。ドライバが読み戻しで端数を丸めても
        /// 「違う」と誤判定しない程度の小ささ（16/65535 ≒ 0.02% で目には見えない）。
        /// </summary>
        private const int SkipWriteTolerance = 16;

        private static RAMP CreateEmptyRamp()
        {
            return new RAMP
            {
                Red = new ushort[256],
                Green = new ushort[256],
                Blue = new ushort[256]
            };
        }

        private static RAMP CreateIdentityRamp()
        {
            var ramp = CreateEmptyRamp();

            for (int i = 0; i < 256; i++)
            {
                ushort value = (ushort)Math.Min(i * 257, 65535);
                ramp.Red[i] = value;
                ramp.Green[i] = value;
                ramp.Blue[i] = value;
            }

            return ramp;
        }

        /// <summary>
        /// 設定から赤・緑・青の倍率（0〜1）を求める。CreateFilteredRamp と同じ式で、ランプの各段にかける倍率そのもの。
        /// 色温度は 6500K 以下なので倍率は 1 を超えないが、念のため最大が 1 を超えたら全体を縮めてチャンネル比を保つ。
        /// </summary>
        private static (double Red, double Green, double Blue) GetChannelFactors(GammaSettings settings)
        {
            var (tempRed, tempGreen, tempBlue) =
                ColorTemperatureHelper.GetMultipliersRelativeToDefault(settings.ColorTemperatureKelvin);

            double red = tempRed;
            double green = (1.0 - settings.Intensity / 100.0 * 0.2) * tempGreen;
            double blue = (1.0 - settings.Intensity / 100.0 * 0.8) * tempBlue;

            double peak = Math.Max(red, Math.Max(green, blue));
            if (peak > 1.0)
            {
                red /= peak;
                green /= peak;
                blue /= peak;
            }

            return (Math.Clamp(red, 0, 1), Math.Clamp(green, 0, 1), Math.Clamp(blue, 0, 1));
        }

        private static RAMP CreateFilteredRamp(GammaSettings settings)
        {
            var ramp = CreateIdentityRamp();
            int intensity = settings.Intensity;
            var (tempRed, tempGreen, tempBlue) =
                ColorTemperatureHelper.GetMultipliersRelativeToDefault(settings.ColorTemperatureKelvin);

            double blueIntensityFactor = 1.0 - intensity / 100.0 * 0.8;
            double greenIntensityFactor = 1.0 - intensity / 100.0 * 0.2;

            for (int i = 1; i < 256; i++)
            {
                double linear = i * 257.0;

                double redValue = linear * tempRed;
                double greenValue = linear * greenIntensityFactor * tempGreen;
                double blueValue = linear * blueIntensityFactor * tempBlue;

                // クリップでチャンネル比が崩れないよう、ピークで正規化する
                double peak = Math.Max(redValue, Math.Max(greenValue, blueValue));
                if (peak > 65535)
                {
                    double scale = 65535.0 / peak;
                    redValue *= scale;
                    greenValue *= scale;
                    blueValue *= scale;
                }

                ramp.Red[i] = (ushort)Math.Round(Math.Clamp(redValue, 0, 65535));
                ramp.Green[i] = (ushort)Math.Round(Math.Clamp(greenValue, 0, 65535));
                ramp.Blue[i] = (ushort)Math.Round(Math.Clamp(blueValue, 0, 65535));
            }

            return ramp;
        }

        private static bool ApplyRamp(RAMP ramp)
        {
            foreach (int delayMs in ApplyRetryDelaysMs)
            {
                if (delayMs > 0)
                    Thread.Sleep(delayMs);

                if (TryApplyRampToDisplays(ramp))
                    return true;
            }

            return false;
        }

        /// <summary>接続中のモニターのデバイス名（\\.\DISPLAY1 など）を列挙する。</summary>
        private static List<string> GetDisplayDeviceNames()
        {
            var devices = new List<string>();
            MonitorEnumProc proc = (hMonitor, _, _, _) =>
            {
                var info = new MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<MONITORINFOEX>()
                };
                if (GetMonitorInfo(hMonitor, ref info) && !string.IsNullOrEmpty(info.szDevice))
                    devices.Add(info.szDevice);
                return true;
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            return devices;
        }

        private static bool TryApplyRampToDisplays(RAMP ramp)
        {
            bool anyVerified = false;
            foreach (string device in GetDisplayDeviceNames())
            {
                if (TryApplyRampToDevice(device, ramp))
                    anyVerified = true;
            }

            // モニターごとに書けたなら、画面全体の DC へは書かない。同じモニターの LUT（ガンマ表）を
            // 1 回の適用で 2 度書き換えることになり、ドライバによっては画面のちらつきの元になるため。
            // どのモニターにも書けなかったときだけ、従来どおり画面全体の DC で試す。
            if (anyVerified)
                return true;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc != IntPtr.Zero)
            {
                try
                {
                    if (TrySetAndVerify(screenDc, ramp, "SCREEN"))
                        anyVerified = true;
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, screenDc);
                }
            }

            return anyVerified;
        }

        /// <summary>モニター 1 台分の DC を作る（呼び出し側で DeleteDC すること）。失敗時は IntPtr.Zero。</summary>
        private static IntPtr CreateDeviceDC(string device)
        {
            IntPtr dc = CreateDC(device, device, null, IntPtr.Zero);
            if (dc == IntPtr.Zero)
                dc = CreateDC("DISPLAY", device, null, IntPtr.Zero);
            return dc;
        }

        private static bool TryApplyRampToDevice(string device, RAMP ramp)
        {
            IntPtr dc = CreateDeviceDC(device);
            if (dc == IntPtr.Zero)
                return false;

            try
            {
                return TrySetAndVerify(dc, ramp, device);
            }
            finally
            {
                DeleteDC(dc);
            }
        }

        // 調査用: モニターごとに、このアプリが最後に書いたランプ。次に書く前に読んだ値がこれと違えば、
        // アプリ以外（OS・ドライバ・ゲーム）がガンマを変えていたことになる（点滅の原因の候補）。
        private static readonly Dictionary<string, RAMP> LastWrittenRamps = new();

        private static bool TrySetAndVerify(IntPtr dc, RAMP ramp, string device)
        {
            // 書く前に今のランプを読み、目標と同じなら書かない。
            // SetDeviceGammaRamp は同じ値を書き直すだけでも、ドライバによっては画面が一瞬点滅する
            // （この PC で目視確認）。起動直後や画面変更（ゲーム起動など）のあとの強制適用が、
            // 同じ色を 2.5 秒ごとに書き直して点滅させていたので、本当に違うときだけ書く。
            // OS やゲームに色を戻されたときは読んだ値が違うので、これまでどおり書き直される。
            var current = CreateEmptyRamp();
            bool readOk = GetDeviceGammaRamp(dc, ref current);
            if (readOk && RampsAreIdentical(ramp, current))
                return true;

            LogExternalChange(device, readOk, current);

            if (!SetDeviceGammaRamp(dc, ref ramp))
            {
                GammaDiagnosticLog.Write($"write-fail {device} target={Describe(ramp)} err={Marshal.GetLastWin32Error()}");
                return false;
            }

            lock (LastWrittenRamps)
                LastWrittenRamps[device] = ramp;

            var actual = CreateEmptyRamp();
            bool verifyReadOk = GetDeviceGammaRamp(dc, ref actual);
            GammaDiagnosticLog.Write(
                $"write {device} from={(readOk ? Describe(current) : "read-fail")} to={Describe(ramp)} " +
                $"readback={(verifyReadOk ? Describe(actual) : "read-fail")}");
            if (!verifyReadOk)
                return false;

            return RampsAreSimilar(ramp, actual);
        }

        /// <summary>
        /// 調査用: 書く直前に読んだランプが、前回このアプリが書いたものと違っていたら記録する。
        /// 前回書いていないモニター（起動直後）は比べられないので記録しない。
        /// </summary>
        private static void LogExternalChange(string device, bool readOk, RAMP current)
        {
            if (!GammaDiagnosticLog.Enabled)
                return;

            RAMP last;
            lock (LastWrittenRamps)
            {
                if (!LastWrittenRamps.TryGetValue(device, out last))
                    return;
            }

            if (!readOk)
                GammaDiagnosticLog.Write($"external? {device} read-fail before write (last={Describe(last)})");
            else if (!RampsAreIdentical(last, current))
                GammaDiagnosticLog.Write($"external {device} last={Describe(last)} now={Describe(current)}");
        }

        /// <summary>調査用: ランプを短く表す（中間 128 段と最大 255 段の R/G/B）。</summary>
        private static string Describe(RAMP ramp)
        {
            return $"[{ramp.Red[128]},{ramp.Green[128]},{ramp.Blue[128]}|{ramp.Red[255]},{ramp.Green[255]},{ramp.Blue[255]}]";
        }
    }
}
