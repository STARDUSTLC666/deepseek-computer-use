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
// menu, menuclose, cloak, uncloak, dialog, dialogclose.
public static class FixtureForm
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string className, string title);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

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
