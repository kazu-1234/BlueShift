using System;
using System.IO;
using System.Text;
using System.Threading;

namespace App1
{
    /// <summary>
    /// ガンマの点滅を調べるための記録（%AppData%\BlueShift\gamma-diag.log）。
    /// 「アプリがガンマを書いた時刻」と「アプリ以外（OS・ドライバ・ゲーム）がガンマを変えていた時刻」を
    /// ミリ秒単位で残し、ユーザーが点滅を見た時刻と照らし合わせて原因を突き止める。
    /// 遷移中は 16ms ごとに書くので、1 行ごとにファイルを開くと UI スレッドが重くなる。
    /// そこでメモリにためておき、一定間隔でまとめて書き出す。
    /// </summary>
    internal static class GammaDiagnosticLog
    {
        /// <summary>記録を有効にするか。原因が分かったら false にして記録を止める。</summary>
        public static readonly bool Enabled = true;

        private const string FileName = "gamma-diag.log";

        /// <summary>ためた記録をファイルへ書き出す間隔（ミリ秒）。</summary>
        private const int FlushIntervalMs = 2000;

        /// <summary>この大きさを超えたら古い側を捨て、KeepBytes だけ残す（ディスクを使い続けないため）。</summary>
        private const long MaxBytes = 4 * 1024 * 1024;
        private const int KeepBytes = 3 * 1024 * 1024;

        private static readonly object Gate = new();
        private static readonly StringBuilder Pending = new();
        private static Timer? _flushTimer;

        /// <summary>1 行を記録する（ローカル時刻・ミリ秒付き）。書き出しはあとでまとめて行う。</summary>
        public static void Write(string message)
        {
            if (!Enabled)
                return;

            lock (Gate)
            {
                Pending.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                    .Append(' ')
                    .Append(message)
                    .Append(Environment.NewLine);

                // 初回の記録で書き出し用のタイマーを作る（記録が無ければタイマーも動かさない）。
                _flushTimer ??= new Timer(_ => Flush(), null, FlushIntervalMs, FlushIntervalMs);
            }
        }

        /// <summary>ためた記録をファイルへ書き出す。終了時にも呼ばれ、最後の記録を失わないようにする。</summary>
        public static void Flush()
        {
            string text;
            lock (Gate)
            {
                if (Pending.Length == 0)
                    return;
                text = Pending.ToString();
                Pending.Clear();
            }

            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    AppSetup.AppName);
                Directory.CreateDirectory(dir);

                string path = Path.Combine(dir, FileName);
                // 書き出しはタイマーと終了処理の両方から来るので、同時に書かないようロックを分ける。
                lock (FileGate)
                {
                    File.AppendAllText(path, text, Encoding.UTF8);
                    TrimIfNeeded(path);
                }
            }
            catch
            {
                // 記録は調査用なので、書けなくてもアプリの動作は止めない。
            }
        }

        private static readonly object FileGate = new();

        private static void TrimIfNeeded(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= MaxBytes)
                return;

            byte[] bytes = File.ReadAllBytes(path);
            int start = bytes.Length - KeepBytes;
            // 行の途中から始まらないよう、次の改行の後ろから残す。
            while (start < bytes.Length && bytes[start] != (byte)'\n')
                start++;
            if (start + 1 < bytes.Length)
                File.WriteAllBytes(path, bytes[(start + 1)..]);
        }
    }
}
