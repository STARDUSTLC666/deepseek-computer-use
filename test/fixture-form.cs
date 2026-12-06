using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Deterministic Computer Use test fixture. Deliberately NOT hosted by a shell
// process, because shell windows are hard-denied by the plugin's safety layer.
//
// Options (any order):
//   --progress-file <path>  write the text box length on every change
//   --geometry-file <path>  poll <path> for commands, acknowledge in <path>.done
//   --many <n>              add n labels and n/10 buttons (UI Automation load)
//   --dark                  black background (capture must not crop dark edges)
//
// Commands (written as "<command>:<unique suffix>"): large, move, restore,
// menu, menuclose, cloak, uncloak, dialog, dialogclose, addressbar (an address
// bar stand-in holding "cmd /c exit", focused), addressfolder (it holds the
// Windows folder), addressclose.
public static class FixtureForm
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string className, string title);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr id, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASS windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetWindowTextW(IntPtr hwnd, string text);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("comctl32.dll")] static extern bool InitCommonControlsEx(ref INITCOMMONCONTROLSEX controls);

    delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS
    {
        public uint style; public WindowProc lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)] struct INITCOMMONCONTROLSEX { public int dwSize, dwICC; }

    static readonly WindowProc BandProc = DefWindowProcW; // kept alive for the window class

    /// Swallows the Return character, so a permitted Return does not ding.
    sealed class QuietEdit : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0102 && m.WParam.ToInt64() == 13) return; // WM_CHAR '\r'
            base.WndProc(ref m);
        }
    }

    /// The parts of the Win32 address band of File Explorer and the file dialogs that the
    /// helper inspects: a window of class "Address Band Root", its edit and its go toolbar.
    sealed class AddressBand
    {
        public IntPtr Band, Edit, Go;
        public QuietEdit Quiet = new QuietEdit();

        public static AddressBand Create(IntPtr parent)
        {
            WNDCLASS windowClass = new WNDCLASS { lpfnWndProc = BandProc, hInstance = GetModuleHandleW(null),
                hbrBackground = new IntPtr(6), lpszClassName = "Address Band Root" }; // COLOR_WINDOW + 1
            RegisterClassW(ref windowClass); // fails harmlessly once the class exists
            INITCOMMONCONTROLSEX controls = new INITCOMMONCONTROLSEX { dwSize = 8, dwICC = 0x4 }; // ICC_BAR_CLASSES
            InitCommonControlsEx(ref controls);
            const int child = 0x40000000, visible = 0x10000000, border = 0x00800000;
            AddressBand band = new AddressBand();
            band.Band = CreateWindowExW(0, "Address Band Root", "", child | visible, 20, 64, 500, 24, parent, new IntPtr(4709), IntPtr.Zero, IntPtr.Zero);
            band.Edit = CreateWindowExW(0, "Edit", "", child | visible | border | 0x0080, 0, 0, 440, 24, band.Band, new IntPtr(4710), IntPtr.Zero, IntPtr.Zero); // ES_AUTOHSCROLL
            band.Go = CreateWindowExW(0, "ToolbarWindow32", "", child | visible | 0x0004 | 0x0040, 444, 0, 56, 24, band.Band, new IntPtr(4711), IntPtr.Zero, IntPtr.Zero); // CCS_NORESIZE | CCS_NODIVIDER
            band.Quiet.AssignHandle(band.Edit);
            return band;
        }
    }

    /// Reports the accumulated wheel deltas it receives, so tests can check scroll direction.
    sealed class WheelPanel : Panel
    {
        public Label Report;
        int vertical, horizontal;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x020A || m.Msg == 0x020E)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (m.Msg == 0x020A) vertical += delta; else horizontal += delta;
                Report.Text = "wheel v=" + vertical + " h=" + horizontal;
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }
    }

    static string Option(string[] args, string name)
    {
        for (int i = 0; i + 1 < args.Length; i++) if (args[i] == name) return args[i + 1];
        return null;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
        Application.EnableVisualStyles();
        Form form = new Form();
        form.Text = "DSH CU Test Form";
        form.Width = 560;
        form.Height = 280;
        form.StartPosition = FormStartPosition.CenterScreen;
        bool dark = Array.IndexOf(args, "--dark") >= 0;
        if (dark) { form.BackColor = Color.Black; form.ForeColor = Color.White; }

        Label label = new Label();
        label.Text = "Computer Use fixture";
        label.Left = 20; label.Top = 12; label.Width = 300;
        form.Controls.Add(label);

        TextBox box = new TextBox();
        box.Name = "cu-test-input";
        box.Left = 20; box.Top = 40; box.Width = 500;
        string progressFile = Option(args, "--progress-file");
        if (progressFile != null)
        {
            box.TextChanged += delegate {
                try { System.IO.File.WriteAllText(progressFile, box.Text.Length.ToString()); } catch { }
            };
        }
        form.Controls.Add(box);

        Button clear = new Button();
        clear.Name = "cu-test-delete";
        clear.Text = "Delete all";
        clear.Left = 20; clear.Top = 90; clear.Width = 140;
        clear.Click += delegate { box.Text = ""; };
        if (dark) { clear.BackColor = SystemColors.Control; clear.ForeColor = SystemColors.ControlText; }
        form.Controls.Add(clear);

        Label status = new Label();
        status.Name = "cu-test-status";
        status.Text = "ready";
        status.Left = 180; status.Top = 98; status.Width = 320;
        form.Controls.Add(status);

        // A solid magenta block at a known client position: screenshot tests locate it
        // in the decoded image to prove that pixels map to the right screen points.
        Panel marker = new Panel();
        marker.Name = "cu-test-marker";
        marker.BackColor = Color.FromArgb(255, 0, 255);
        marker.Left = 40; marker.Top = 160; marker.Width = 24; marker.Height = 24;
        form.Controls.Add(marker);

        Label wheelReport = new Label();
        wheelReport.Name = "cu-test-wheel-report";
        wheelReport.Text = "wheel v=0 h=0";
        wheelReport.Left = 300; wheelReport.Top = 200; wheelReport.Width = 220;
        form.Controls.Add(wheelReport);
        WheelPanel wheel = new WheelPanel();
        wheel.Name = "cu-test-wheel";
        wheel.Report = wheelReport;
        wheel.BackColor = dark ? Color.DimGray : Color.LightSteelBlue;
        wheel.Left = 300; wheel.Top = 140; wheel.Width = 220; wheel.Height = 56;
        form.Controls.Add(wheel);

        string many = Option(args, "--many");
        int count;
        if (many != null && int.TryParse(many, out count) && count > 0)
        {
            form.Width = 900; form.Height = 700;
            FlowLayoutPanel panel = new FlowLayoutPanel();
            panel.Name = "cu-test-many";
            panel.Left = 20; panel.Top = 230; panel.Width = 840; panel.Height = 400;
            panel.AutoScroll = true;
            for (int i = 1; i <= count; i++)
            {
                Control item = i % 10 == 0 ? (Control)new Button() : new Label();
                item.Text = (i % 10 == 0 ? "Action " : "Item ") + i;
                item.Width = 90; item.Height = 22;
                panel.Controls.Add(item);
            }
            form.Controls.Add(panel);
        }

        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("Copy");
        menu.Items.Add("Paste");
        menu.Items.Add("Delete item");
        menu.AutoClose = false;

        string geometryFile = Option(args, "--geometry-file");
        if (geometryFile != null)
        {
            // Keep this dedicated input target outside other applications' z-order during the holding test.
            form.TopMost = true;
            string path = geometryFile;
            string previous = "";
            Rectangle original = Rectangle.Empty;
            AddressBand address = null;
            Timer timer = new Timer();
            timer.Interval = 40;
            timer.Tick += delegate {
                try
                {
                    if (!System.IO.File.Exists(path)) return;
                    string command = System.IO.File.ReadAllText(path);
                    if (command == previous) return;
                    if (original.IsEmpty) original = form.Bounds;
                    previous = command;
                    bool dialog = false;
                    if (command.StartsWith("large:")) form.ClientSize = new Size(1920, 1080);
                    else if (command.StartsWith("move:")) form.Location = new Point(form.Left + 24, form.Top + 12);
                    else if (command.StartsWith("restore:")) form.Bounds = original;
                    else if (command.StartsWith("menu:")) menu.Show(form, new Point(200, 120));
                    else if (command.StartsWith("menuclose:")) menu.Close();
                    else if (command.StartsWith("cloak:") || command.StartsWith("uncloak:"))
                    {
                        int cloak = command.StartsWith("cloak:") ? 1 : 0;
                        DwmSetWindowAttribute(form.Handle, 13, ref cloak, sizeof(int)); // DWMWA_CLOAK
                    }
                    else if (command.StartsWith("addressbar:") || command.StartsWith("addressfolder:"))
                    {
                        if (address == null) address = AddressBand.Create(form.Handle);
                        SetWindowTextW(address.Edit, command.StartsWith("addressbar:") ? "cmd /c exit"
                            : Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                        SetFocus(address.Edit);
                    }
                    else if (command.StartsWith("addressclose:"))
                    {
                        if (address != null) DestroyWindow(address.Band);
                        address = null;
                        box.Focus();
                    }
                    else if (command.StartsWith("dialog:")) dialog = true;
                    else if (command.StartsWith("dialogclose:"))
                    {
                        IntPtr open = FindWindowW("#32770", "DSH CU Test Dialog");
                        if (open != IntPtr.Zero) PostMessageW(open, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
                    }
                    else { previous = ""; return; }
                    System.IO.File.WriteAllText(path + ".done", command);
                    // The modal loop keeps pumping this timer, so later commands still arrive.
                    if (dialog) MessageBox.Show(form, "Delete all fixture items?", "DSH CU Test Dialog", MessageBoxButtons.OKCancel);
                }
                catch (System.IO.IOException) { }
            };
            timer.Start();
        }

        Application.Run(form);
    }
}
