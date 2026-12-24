using System.Windows.Forms;

namespace RemoteFlow;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        try
        {
            Diag.Log("Main start");
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            Application.ThreadException += (_, e) =>
            {
                Diag.Log("ThreadException: " + e.Exception);
                MessageBox.Show("程序发生异常：" + e.Exception.Message, "RemoteFlow",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Diag.Log("UnhandledException: " + e.ExceptionObject);
            };

            var config = AppConfig.Load();
            Diag.Log("config loaded");
            var form = new MainForm(config);
            Diag.Log("MainForm created");
            Application.Run(form);
            Diag.Log("Main exited normally");
        }
        catch (Exception ex)
        {
            Diag.Log("FATAL: " + ex);
            MessageBox.Show("程序启动失败：" + ex.Message, "RemoteFlow",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}