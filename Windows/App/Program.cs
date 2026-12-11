namespace WeekStride;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args is ["--smoke", var output])
        {
            try { return WindowsSmoke.Run(Path.GetFullPath(output)); }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        if (args.Length != 0)
        {
            MessageBox.Show("Unknown command line options.", "WeekStride", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeekStride");
        try
        {
            // A second instance must not open the same ledger for writing.
            using var instance = new Mutex(true, @"Local\WeekStride.Desktop", out var firstInstance);
            if (!firstInstance)
            {
                MessageBox.Show("WeekStride is already open. Use its taskbar or notification area icon.", "WeekStride");
                return 0;
            }
            var settings = DesktopSettings.Load(directory);
            using var app = new MainForm(new LedgerStore(directory), settings, directory);
            Application.Run(app);
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "WeekStride", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
