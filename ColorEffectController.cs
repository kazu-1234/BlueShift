using System;
using System.Runtime.InteropServices;

namespace App1
{
    /// <summary>
    /// 拡大鏡 API（Magnification.dll）の全画面カラーエフェクトで画面の色を変える。
    /// ガンマ（SetDeviceGammaRamp）はドライバの色の表（LUT）を書き換えるため、この PC では書くたびに画面が一瞬点滅した。
    /// カラーエフェクトは Windows の画面合成（DWM）の段階で色行列をかけるので、LUT に触れず点滅しない（目視で確認）。
    /// エフェクトはこのプロセスが終わると Windows が自動で外すので、強制終了しても色が残らない。
    /// </summary>
    internal static class ColorEffectController
    {
        /// <summary>今かかっている行列と目標の差が、各成分この値以内なら「かかっている」とみなす（1.0 = 100%）。</summary>
        private const float AppliedTolerance = 0.002f;

        // MAGCOLOREFFECT: 5×5 の色行列（行優先）。対角の [0]=赤、[6]=緑、[12]=青、[18]=アルファ、[24]=平行移動用で 1 固定。
        [StructLayout(LayoutKind.Sequential)]
        private struct MAGCOLOREFFECT
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 25)]
            public float[] transform;
        }

        [DllImport("Magnification.dll")]
        private static extern bool MagInitialize();

        [DllImport("Magnification.dll")]
        private static extern bool MagSetFullscreenColorEffect(ref MAGCOLOREFFECT pEffect);

        [DllImport("Magnification.dll")]
        private static extern bool MagGetFullscreenColorEffect(ref MAGCOLOREFFECT pEffect);

        /// <summary>拡大鏡 API を初期化する。使えない環境（DLL が無い・初期化失敗）なら false。</summary>
        public static bool TryInitialize()
        {
            try
            {
                return MagInitialize();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        /// <summary>赤・緑・青に倍率をかける（1, 1, 1 で色を変えない）。成功なら true。</summary>
        public static bool TrySet(double red, double green, double blue)
        {
            var effect = CreateDiagonal((float)red, (float)green, (float)blue);
            try
            {
                return MagSetFullscreenColorEffect(ref effect);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        /// <summary>
        /// 目標の倍率が今かかっているかを調べる。Windows の拡大鏡・カラーフィルターなど、
        /// 別の機能に上書きされたときに false になり、呼び出し側の見張り処理がかけ直す。
        /// </summary>
        public static bool IsApplied(double red, double green, double blue)
        {
            var actual = new MAGCOLOREFFECT { transform = new float[25] };
            try
            {
                if (!MagGetFullscreenColorEffect(ref actual))
                    return false;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }

            var expected = CreateDiagonal((float)red, (float)green, (float)blue);
            for (int i = 0; i < 25; i++)
            {
                if (Math.Abs(expected.transform[i] - actual.transform[i]) > AppliedTolerance)
                    return false;
            }

            return true;
        }

        private static MAGCOLOREFFECT CreateDiagonal(float red, float green, float blue)
        {
            var effect = new MAGCOLOREFFECT { transform = new float[25] };
            effect.transform[0] = red;
            effect.transform[6] = green;
            effect.transform[12] = blue;
            effect.transform[18] = 1f; // アルファはそのまま
            effect.transform[24] = 1f; // 同次座標の 1（平行移動なし）
            return effect;
        }
    }
}
