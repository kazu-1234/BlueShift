using Microsoft.UI.Dispatching;
using System;

namespace App1
{
    /// <summary>ガンマ強度・色温度の即時適用となめらかな遷移を管理する。</summary>
    public sealed class GammaTransitionService
    {
        private const int FrameIntervalMs = 16;
        private static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(2500);

        /// <summary>
        /// 遷移の予定時間をこれ以上過ぎても終わらない遷移は「止まっている」とみなす猶予。
        /// 遷移中は再適用（強制適用）を控えるため、遷移が止まったままだと色が永久に載らなくなる。それを防ぐ保険。
        /// </summary>
        private static readonly TimeSpan StallGrace = TimeSpan.FromSeconds(2);

        // Microsoft.UI.Xaml.DispatcherTimer ではなく DispatcherQueueTimer を使う。
        // XAML の DispatcherTimer は窓（XAML）を一度も作っていないと Tick が来ないため、
        // --background（ログオン時の自動起動）では遷移が始まったまま進まず、色が変わらなかった。
        // DispatcherQueueTimer は UI スレッドの DispatcherQueue だけで動くので、窓が無くても Tick が来る。
        private readonly DispatcherQueueTimer _timer;
        private GammaSettings _fromSettings;
        private GammaSettings _toSettings;
        private DateTime _startTime;
        private TimeSpan _duration;
        private GammaSettings _appliedSettings;
        private bool _isAnimating;
        // 遷移を始めてからまだ 1 フレームも描いていないなら true。最初のフレームで開始時刻を取り直す。
        private bool _waitingFirstFrame;
        // 遷移の途中で目標が変わった（スライダーのドラッグなど）なら true。出だしから動く ease-out で追従する。
        private bool _isRetarget;
        // 遷移のフレームで最後に画面へ書き込めた設定（未書き込み・失敗なら null）。
        // 遷移の出だしと終わりは進み方がゆるやかで、整数に丸めた値が何フレームも同じになる。
        // 同じ値を毎フレーム SetDeviceGammaRamp し直すと、ログオン直後などにドライバ側で画面がちらつく元になるので、
        // 値が変わったフレームだけ書き込む。
        private GammaSettings? _lastWrittenSettings;

        /// <summary>UI スレッド（DispatcherQueue のあるスレッド）で生成すること。</summary>
        public GammaTransitionService()
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread()
                ?? throw new InvalidOperationException("GammaTransitionService must be created on a DispatcherQueue thread.");
            _timer = dispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(FrameIntervalMs);
            _timer.IsRepeating = true;
            _timer.Tick += Timer_Tick;
        }

        public GammaSettings AppliedSettings => _appliedSettings;

        /// <summary>
        /// 遷移中なら true。ただし予定時間＋猶予を過ぎても終わらない遷移は止まっているとみなして false を返し、
        /// 呼び出し側の強制適用（ForceApply）で正しい色へ戻せるようにする。
        /// </summary>
        public bool IsAnimating =>
            _isAnimating && DateTime.UtcNow - _startTime < _duration + StallGrace;

        /// <summary>既定の遷移時間（起動・スケジュール切替で共有）。</summary>
        public static TimeSpan DefaultAnimationDuration => DefaultDuration;

        /// <summary>スライダードラッグ等、即時反映する。</summary>
        public void ApplyImmediate(GammaSettings settings)
        {
            StopAnimation();
            var clamped = settings.Clamp();
            if (ApplySettings(clamped))
            {
                _appliedSettings = clamped;
                _lastWrittenSettings = clamped;
            }
            else
            {
                _lastWrittenSettings = null;
            }
        }

        /// <summary>OS によるガンマリセット後など、同一設定でも再適用する。</summary>
        /// <returns>GDI 適用に成功した場合 true。</returns>
        public bool ForceApply(GammaSettings settings)
        {
            StopAnimation();
            var clamped = settings.Clamp();
            if (!ApplySettings(clamped))
            {
                _lastWrittenSettings = null;
                return false;
            }

            _appliedSettings = clamped;
            _lastWrittenSettings = clamped;
            return true;
        }

        /// <summary>遷移状態を恒等（Off）に合わせ、必要なら実際のガンマもリセットする。</summary>
        public void ResetToOff(bool applyToDisplay = true)
        {
            StopAnimation();
            _appliedSettings = GammaSettings.Off;
            if (!applyToDisplay)
            {
                // 画面に書いていないので「何が載っているか不明」として、次のフレームで必ず書く
                _lastWrittenSettings = null;
                return;
            }

            // 起動直後は画面がもともと恒等のことが多い。そのときは書き込みを省き、
            // ログオン直後のドライバへ余計な SetDeviceGammaRamp を送らない（書かなくても見た目は同じ）。
            if (GammaController.IsLikelyApplied(GammaSettings.Off))
            {
                _lastWrittenSettings = GammaSettings.Off;
                return;
            }

            _lastWrittenSettings = GammaController.ResetGamma() ? GammaSettings.Off : null;
        }

        /// <summary>指定強度のみへ遷移する（色温度は中立）。</summary>
        public void AnimateTo(int targetIntensity, TimeSpan? duration = null)
        {
            AnimateTo(new GammaSettings
            {
                Intensity = targetIntensity,
                ColorTemperatureKelvin = GammaSettings.DefaultColorTemperatureKelvin
            }, duration);
        }

        /// <summary>指定設定へなめらかに遷移する。</summary>
        public void AnimateTo(GammaSettings targetSettings, TimeSpan? duration = null)
        {
            targetSettings = targetSettings.Clamp();
            if (!_isAnimating && _appliedSettings.Equals(targetSettings))
                return;

            // 同じ目標へ遷移中なら何もしない。ページ表示や再適用で同じ目標が何度も来るたびに
            // 開始時刻を取り直すと、遷移がいつまでも終わらず、のびて見えるため。
            if (_isAnimating && _toSettings.Equals(targetSettings))
                return;

            // 遷移の途中で目標が変わったかを覚えておく（Timer_Tick のカーブの選び分けに使う）
            _isRetarget = _isAnimating;
            _fromSettings = _appliedSettings;
            _toSettings = targetSettings;
            _startTime = DateTime.UtcNow;
            _duration = duration ?? DefaultDuration;
            _isAnimating = true;
            _waitingFirstFrame = true;
            _timer.Start();
        }

        public void Stop()
        {
            StopAnimation();
        }

        private void Timer_Tick(object? sender, object e)
        {
            // 起動直後など UI スレッドが忙しいと最初のフレームが遅れ、その遅れの分だけ 1 フレーム目で
            // 色が大きく跳ぶ。最初のフレームを遷移の開始とみなして、0 から少しずつ進める。
            if (_waitingFirstFrame)
            {
                _waitingFirstFrame = false;
                _startTime = DateTime.UtcNow;
            }

            var elapsed = DateTime.UtcNow - _startTime;
            double progress = _duration.TotalMilliseconds <= 0
                ? 1.0
                : Math.Min(1.0, elapsed.TotalMilliseconds / _duration.TotalMilliseconds);

            // 通常は smoothstep（ゆっくり始まりゆっくり終わる）。ただし smoothstep は出だしの傾きが 0 なので、
            // ドラッグのように目標が次々に変わってそのたびにやり直すと、ほとんど進まず色が追いつかない。
            // 途中で目標が変わったときは ease-out（1-(1-t)^3。出だしから動き、減速して止まる）にして、今の色から追従させる。
            progress = _isRetarget
                ? 1.0 - Math.Pow(1.0 - progress, 3)
                : progress * progress * (3.0 - 2.0 * progress);

            var current = new GammaSettings
            {
                Intensity = (int)Math.Round(
                    _fromSettings.Intensity + (_toSettings.Intensity - _fromSettings.Intensity) * progress),
                ColorTemperatureKelvin = (int)Math.Round(
                    _fromSettings.ColorTemperatureKelvin
                    + (_toSettings.ColorTemperatureKelvin - _fromSettings.ColorTemperatureKelvin) * progress)
            };

            var clamped = current.Clamp();
            // アニメ中は論理進捗を保持し、GDI 失敗時は次フレームで再試行する（失敗したら null に戻して必ず書き直す）。
            // 前のフレームと同じ値なら書き込まない（_lastWrittenSettings の説明を参照）。
            if (!_lastWrittenSettings.HasValue || !_lastWrittenSettings.Value.Equals(clamped))
                _lastWrittenSettings = ApplySettings(clamped) ? clamped : null;
            _appliedSettings = clamped;

            if (progress >= 1.0)
                StopAnimation();
        }

        private void StopAnimation()
        {
            _timer.Stop();
            _isAnimating = false;
        }

        private static bool ApplySettings(GammaSettings settings)
        {
            return GammaController.SetGamma(settings);
        }
    }
}
