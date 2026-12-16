// v1.5.1

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using WinUiShared;

namespace App1
{
    /// <summary>
    /// プロセス寿命: トレイ・ガンマ・二重起動イベント。MainWindow は都度生成（ADM 同等）。
    /// 共通処理（二重起動・トレイ・復帰監視・終了の一本化）は WinUiShared.AppRuntimeBase。
    /// ここにはガンマ（色温度）の適用・スケジュール・復帰時の再適用だけを書く。
    /// </summary>
    public sealed class AppRuntime : AppRuntimeBase
    {
        private readonly Settings _settings;
        private readonly ObservableCollection<Pattern> _patterns;
        private readonly AppState _appState;
        private readonly GammaTransitionService _gammaTransition = new();
        // 次のスケジュール切替（例: 07:00 / 18:00）で色を変えるタイマー。XAML の DispatcherTimer は
        // 窓を作っていない --background 起動では Tick が来ないので、DispatcherQueueTimer を使う（GammaTransitionService と同じ理由）。
        private readonly DispatcherQueueTimer _gammaScheduleTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();

        private bool _gammaInitialized;
        private bool _gammaPreviewActive;

        public AppRuntime(Application app, Settings settings)
            : base(app, settings)
        {
            _settings = settings;
            _patterns = new ObservableCollection<Pattern>(_settings.Patterns.OrderBy(p => p.Time));
            _appState = new AppState(_settings, _patterns);
            WireAppStateGammaHooks();
        }

        public AppState AppState => _appState;
        public Settings Settings => _settings;

        protected override Window CreateMainWindow() => new MainWindow(this);

        /// <summary>コア（ガンマ）をトレイより先に初期化する（SPM 同型・ログオン直後の未適用を防ぐ）。</summary>
        protected override void OnStartCore()
        {
            // 調査用の記録: 点滅とアプリの起動が重なっていないかを見分けるため、起動時刻を残す。
            GammaDiagnosticLog.Write($"start args=\"{string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}\"");
            RegisterGammaResetOnExit();
            EnsureGamma();
        }

        /// <summary>終了時（窓を閉じた後）。タイマーと遷移を止め、画面のガンマを元に戻す。</summary>
        protected override void OnExitCore()
        {
            _gammaScheduleTimer.Stop();
            _gammaTransition.Stop();
            GammaController.ResetGamma();
            GammaDiagnosticLog.Write("exit");
            GammaDiagnosticLog.Flush();
        }

        private void WireAppStateGammaHooks()
        {
            _appState.ApplyTrayIconVisibility = ApplyTrayIconVisibility;
            _appState.SavePatterns = () => { };
            _appState.PreviewGamma = settings =>
            {
                _gammaPreviewActive = true;
                // スライダーで強さ・色温度を変えるときも、一瞬で変えずになめらかに遷移させる
                _gammaTransition.AnimateTo(settings);
            };
            _appState.RefreshGamma = () =>
            {
                _gammaPreviewActive = false;
                ApplyCurrentGamma();
            };
            _appState.RescheduleTimer = ScheduleNextGammaCheck;
        }

        private void EnsureGamma()
        {
            if (_gammaInitialized)
                return;

            _gammaInitialized = true;
            _gammaScheduleTimer.Tick += (_, _) =>
            {
                if (_gammaPreviewActive)
                    return;
                ApplyCurrentGamma();
                ScheduleNextGammaCheck();
            };

            _gammaTransition.ResetToOff(applyToDisplay: true);
            // 起動時は Off から今の設定へなめらかに遷移させる。先に遷移を始めておくと、
            // 直後の BeginStartupPeriod による強制適用は遷移中として目標合わせだけになる（ApplyGamma 参照）。
            ApplyCurrentGamma();
            ResumeCoordinator?.BeginStartupPeriod();
            ScheduleNextGammaCheck();
        }

        protected override void OnResumeApplyCore()
        {
            if (!_gammaInitialized)
                return;

            try
            {
                _gammaPreviewActive = false;
                RestartGammaTimers();
                ApplyCurrentGamma(forceReapply: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"OnResumeApply failed: {ex.Message}");
            }
        }

        /// <summary>UI スレッドへ積めなかったとき（任意スレッド）。UI 更新なしで期待ガンマを Force 適用。</summary>
        protected override void OnResumeApplyDirectCore()
        {
            if (!_gammaInitialized)
                return;

            _gammaPreviewActive = false;
            ForceApplyExpectedGammaDirect();
        }

        protected override bool UseResumeWatchdog => true;

        protected override void OnResumeWatchdogCore()
        {
            if (!_gammaInitialized)
                return;

            EnsureGammaApplied();
            RestartGammaTimers();
        }

        /// <summary>期待ガンマがまだ画面に載っていなければ true（復帰後、載るまで最大 180 秒 Force を続ける）。</summary>
        protected override bool UseContinueForcing => true;

        protected override bool NeedsContinueForcing()
        {
            if (IsExitingProcess || !_gammaInitialized || _gammaPreviewActive)
                return false;
            if (!TryGetExpectedGammaSettings(out var expected))
                return false;
            return !GammaController.IsLikelyApplied(expected);
        }

        /// <summary>UI 更新なしで期待ガンマを ForceApply（任意スレッド可）。</summary>
        private void ForceApplyExpectedGammaDirect()
        {
            try
            {
                // 遷移中は値が変わるフレームごとに適用し直しているので、ここで強制適用して最終値へ飛ばさない
                if (_gammaTransition.IsAnimating)
                    return;

                if (!TryGetExpectedGammaSettings(out var expected))
                {
                    if (!_settings.IsFilterEnabled || !_patterns.Any())
                        _gammaTransition.ForceApply(GammaSettings.Off);
                    return;
                }

                _gammaTransition.ForceApply(expected);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ForceApplyExpectedGammaDirect failed: {ex.Message}");
            }
        }

        /// <summary>スリープ復帰後などにスケジュール用タイマーを起こす。</summary>
        private void RestartGammaTimers()
        {
            ScheduleNextGammaCheck();
        }

        private void EnsureGammaApplied()
        {
            if (IsExitingProcess || !_gammaInitialized || _gammaPreviewActive)
                return;

            if (ResumeCoordinator?.ShouldForceApply == true)
            {
                ApplyCurrentGamma(forceReapply: true);
                return;
            }

            // 遷移中は画面が途中の色なので「未適用」と誤判定される。遷移が値の変わるフレームごとに適用するので任せる。
            if (_gammaTransition.IsAnimating)
                return;

            if (!TryGetExpectedGammaSettings(out var expected))
                return;

            if (GammaController.IsLikelyApplied(expected))
                return;

            _gammaTransition.ForceApply(expected);
        }

        private bool TryGetExpectedGammaSettings(out GammaSettings settings)
        {
            settings = GammaSettings.Off;

            if (!_settings.IsFilterEnabled || !_patterns.Any())
                return false;

            var currentPattern = ScheduleHelper.ResolveActivePattern(_patterns, DateTime.Now);
            if (currentPattern == null)
                return false;

            settings = GammaSettings.FromPattern(currentPattern);
            return true;
        }

        private void ScheduleNextGammaCheck()
        {
            _gammaScheduleTimer.Stop();
            var delay = ScheduleHelper.GetDelayUntilNextTransition(_patterns, DateTime.Now);
            _gammaScheduleTimer.Interval = delay ?? TimeSpan.FromHours(1);
            _gammaScheduleTimer.Start();
        }

        private void ApplyCurrentGamma(bool forceReapply = false)
        {
            try
            {
                ApplyCurrentGammaCore(forceReapply);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ApplyCurrentGamma failed: {ex.Message}");
            }
        }

        private void ApplyCurrentGammaCore(bool forceReapply)
        {
            if (_gammaPreviewActive)
                return;

            if (!_settings.IsFilterEnabled)
            {
                ApplyGamma(GammaSettings.Off, forceReapply);
                _appState.UpdateRuntimeStatus(
                    Strings.Get("Status_FilterDisabled"),
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
                    null,
                    null);
                return;
            }

            if (!_patterns.Any())
            {
                ApplyGamma(GammaSettings.Off, forceReapply);
                _appState.UpdateRuntimeStatus(
                    Strings.Get("Status_NoSchedule"),
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
                    null,
                    null);
                return;
            }

            var currentPattern = ScheduleHelper.ResolveActivePattern(_patterns, DateTime.Now);
            if (currentPattern == null)
            {
                ApplyGamma(GammaSettings.Off, forceReapply);
                return;
            }

            var gamma = GammaSettings.FromPattern(currentPattern);
            ApplyGamma(gamma, forceReapply);
            _appState.UpdateRuntimeStatus(
                Strings.Format(
                    "Status_Applied",
                    gamma.Intensity,
                    gamma.ColorTemperatureKelvin,
                    currentPattern.TimeRangeDisplay),
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
                gamma,
                currentPattern);
        }

        private void ApplyGamma(GammaSettings settings, bool forceReapply)
        {
            // 遷移中の強制適用は目標値へ瞬時に飛んでしまうので、遷移の目標を合わせるだけにする。
            // 遷移は値が変わるフレームごとに SetDeviceGammaRamp し直すため、OS にガンマを戻されても次に値が変わるフレームで載る（遷移後は見張り処理が戻す）。
            // 調査用の記録: どの理由（通常 / 強制適用）でどの色を目標にしたかを残す。
            GammaDiagnosticLog.Write(
                $"apply force={forceReapply} animating={_gammaTransition.IsAnimating} " +
                $"intensity={settings.Intensity} kelvin={settings.ColorTemperatureKelvin}");
            if (forceReapply && !_gammaTransition.IsAnimating)
                _gammaTransition.ForceApply(settings);
            else
                _gammaTransition.AnimateTo(settings);
        }

        private static void RegisterGammaResetOnExit()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                GammaController.ResetGamma();
                // ためている調査用の記録を、プロセスが終わる前に書き出す。
                GammaDiagnosticLog.Flush();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, _) =>
            {
                GammaController.ResetGamma();
                // 異常終了でも、直前の調査用の記録を失わないよう書き出す。
                GammaDiagnosticLog.Flush();
            };
        }
    }
}
