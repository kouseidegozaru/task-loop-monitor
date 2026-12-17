using System;
using System.Threading;
using System.Windows;

namespace TaskBoard
{
    public partial class App : Application
    {
        // 単一インスタンス化。プロセスが終わるまで保持し続ける（解放しない）。
        static Mutex singleInstance;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool createdNew = true;
            try
            {
                singleInstance = new Mutex(true, "Local\\TaskBoard_SingleInstance", out createdNew);
            }
            catch
            {
                // Mutex を作れない環境では二重起動防止なしで起動する（起動自体は止めない）
                singleInstance = null;
                createdNew = true;
            }
            if (!createdNew)
            {
                // 2つ目は案内を出して起動しない。StartupUri の MainWindow を作らせない。
                if (singleInstance != null) { singleInstance.Close(); singleInstance = null; }
                StartupUri = null;
                MessageBox.Show("タスクリストはすでに起動しています。\n二重起動はできないため、この画面は閉じます。",
                    "タスクリスト", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            base.OnStartup(e);
        }
    }
}
