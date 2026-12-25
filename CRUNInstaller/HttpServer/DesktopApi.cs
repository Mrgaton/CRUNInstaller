using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        private delegate bool WindowVisitor(IntPtr window, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential)] private struct Rectangle4 { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public IntPtr Extra; }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyboardInput Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }

        [DllImport("user32")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr parameter);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Rectangle4 rectangle);
        [DllImport("user32")] private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
        [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);

        private static void MapDesktop()
        {
            MapAsync("desktop/clipboard", args => OnStaThread(() => new
            {
                text = Clipboard.ContainsText() ? Clipboard.GetText() : null,
                files = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Cast<string>().ToArray() : null,
                image = Clipboard.ContainsImage() ? ToPng(Clipboard.GetImage()) : null,
            }));

            MapAsync("desktop/setclipboard", args => OnStaThread(() =>
            {
                if (args.Has("files"))
                {
                    var files = new StringCollection();
                    files.AddRange(args.List("files").Select(Environment.ExpandEnvironmentVariables).ToArray());
                    Clipboard.SetFileDropList(files);
                }
                else if (args.Has("image"))
                {
                    using var stream = new MemoryStream(Convert.FromBase64String(args.Text("image")));
                    using var image = Image.FromStream(stream);
                    Clipboard.SetImage(image);
                }
                else if (string.IsNullOrEmpty(args.Text("text"))) Clipboard.Clear();
                else Clipboard.SetText(args.Text("text"));

                return true;
            }));

            Map("desktop/notify", args =>
            {
                string title = args.Text("title", "CRUN");
                string message = args.Require("message");

                _ = OnStaThread(() =>
                {
                    using var icon = new NotifyIcon { Icon = SystemIcons.Information, Visible = true };
                    icon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info);

                    for (int i = 0; i < 50; i++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(100);
                    }

                    return true;
                });

                return true;
            });

            Map("desktop/screenshot", args =>
            {
                var bounds = args.Has("screen") ? Screen.AllScreens[args.Number("screen")].Bounds : SystemInformation.VirtualScreen;

                using var bitmap = new Bitmap(bounds.Width, bounds.Height);
                using (var graphics = Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);

                return new { width = bounds.Width, height = bounds.Height, png = ToPng(bitmap) };
            });

            Map("desktop/windows", args =>
            {
                var windows = new List<object>();
                IntPtr active = GetForegroundWindow();

                EnumWindows((window, _) =>
                {
                    var title = new StringBuilder(512);

                    if (!IsWindowVisible(window) || GetWindowText(window, title, title.Capacity) == 0) return true;

                    GetWindowThreadProcessId(window, out int pid);
                    GetWindowRect(window, out var area);

                    windows.Add(new
                    {
                        handle = window.ToInt64(),
                        title = title.ToString(),
                        pid,
                        x = area.Left,
                        y = area.Top,
                        width = area.Right - area.Left,
                        height = area.Bottom - area.Top,
                        minimized = IsIconic(window),
                        active = window == active,
                    });

                    return true;
                }, IntPtr.Zero);

                return windows;
            });

            Map("desktop/window", args =>
            {
                var window = new IntPtr(args.Long("handle"));
                if (!IsWindow(window)) throw new ArgumentException("The window does not exist.");

                switch (args.Require("action").ToLowerInvariant())
                {
                    case "focus":
                        if (IsIconic(window)) ShowWindow(window, 9);
                        return SetForegroundWindow(window);

                    case "minimize": ShowWindow(window, 6); break;
                    case "maximize": ShowWindow(window, 3); break;
                    case "restore": ShowWindow(window, 9); break;
                    case "close": return PostMessage(window, 0x10, IntPtr.Zero, IntPtr.Zero);

                    case "move":
                        GetWindowRect(window, out var area);
                        return MoveWindow(window, args.Number("x", area.Left), args.Number("y", area.Top),
                            args.Number("width", area.Right - area.Left), args.Number("height", area.Bottom - area.Top), true);

                    case "topmost": return SetWindowPos(window, new IntPtr(args.Flag("enabled", true) ? -1 : -2), 0, 0, 0, 0, 3);
                    default: throw new ArgumentException("Unknown window action.");
                }

                return true;
            });

            Map("desktop/keys", args =>
            {
                ushort[] keys = args.Require("keys").Split('+').Select(ParseKey).ToArray();

                Send(keys.Select(key => Key(key, 0, 0)).Concat(keys.Reverse().Select(key => Key(key, 0, 2))).ToArray());
                return true;
            });

            Map("desktop/type", args =>
            {
                Send(args.Require("text").Replace("\r\n", "\n").SelectMany(letter => letter == '\n'
                    ? new[] { Key(13, 0, 0), Key(13, 0, 2) }
                    : new[] { Key(0, letter, 4), Key(0, letter, 6) }).ToArray());

                return true;
            });

            Map("desktop/mouse", args =>
            {
                if (args.Has("x") && args.Has("y")) SetCursorPos(args.Number("x"), args.Number("y"));

                string button = args.Text("button", "left").ToLowerInvariant();
                uint down = button == "right" ? 0x8u : button == "middle" ? 0x20u : 0x2u;
                Input press = Mouse(down, 0), release = Mouse(down << 1, 0);

                switch (args.Text("action", "move").ToLowerInvariant())
                {
                    case "move": break;
                    case "click": Send(press, release); break;
                    case "double": Send(press, release, press, release); break;
                    case "down": Send(press); break;
                    case "up": Send(release); break;
                    case "scroll": Send(Mouse(0x800, unchecked((uint)args.Number("delta", -120)))); break;
                    default: throw new ArgumentException("Unknown mouse action.");
                }

                return true;
            });

            Map("desktop/open", args =>
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = args.FilePath("target"),
                    Arguments = args.Text("args", string.Empty),
                    UseShellExecute = true,
                });

                return true;
            });

            MapDialogs();
        }

        private static void MapDialogs()
        {
            MapAsync("dialog/open", args => ShowDialog(owner =>
            {
                using var dialog = new OpenFileDialog { Multiselect = args.Flag("multiple"), Filter = args.Text("filter", "All files|*.*"), Title = args.Text("title") };
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileNames : null;
            }));

            MapAsync("dialog/save", args => ShowDialog(owner =>
            {
                using var dialog = new SaveFileDialog { Filter = args.Text("filter", "All files|*.*"), FileName = args.Text("name"), Title = args.Text("title") };
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.FileName : null;
            }));

            MapAsync("dialog/folder", args => ShowDialog(owner =>
            {
                using var dialog = new FolderBrowserDialog { Description = args.Text("title", string.Empty) };
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null;
            }));

            MapAsync("dialog/message", args => ShowDialog(owner => MessageBox.Show(owner, args.Require("text"), args.Text("title", "CRUN"),
                (MessageBoxButtons)Enum.Parse(typeof(MessageBoxButtons), args.Text("buttons", "OK"), true),
                (MessageBoxIcon)Enum.Parse(typeof(MessageBoxIcon), args.Text("icon", "None"), true)).ToString().ToLowerInvariant()));
        }

        private static System.Threading.Tasks.Task<object> ShowDialog(Func<IWin32Window, object> show) => OnStaThread(() =>
        {
            using var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen };
            owner.Show();
            owner.Activate();

            return show(owner);
        });

        private static string ToPng(Image image)
        {
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);

            return Convert.ToBase64String(stream.ToArray());
        }

        private static ushort ParseKey(string name)
        {
            string key = name.Trim();

            switch (key.ToLowerInvariant())
            {
                case "ctrl": return (ushort)Keys.ControlKey;
                case "alt": return (ushort)Keys.Menu;
                case "shift": return (ushort)Keys.ShiftKey;
                case "win": return (ushort)Keys.LWin;
                case "enter": return (ushort)Keys.Return;
                case "esc": return (ushort)Keys.Escape;
                case "del": return (ushort)Keys.Delete;
                case "backspace": return (ushort)Keys.Back;
            }

            if (key.Length == 1 && char.IsDigit(key[0])) key = "D" + key;

            return (ushort)(Keys)Enum.Parse(typeof(Keys), key, true);
        }

        private static Input Key(ushort key, ushort scan, uint flags) => new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Key = key, Scan = scan, Flags = flags } } };

        private static Input Mouse(uint flags, uint data) => new Input { Type = 0, Data = new InputUnion { Mouse = new MouseInput { Flags = flags, Data = data } } };

        private static void Send(params Input[] inputs)
        {
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
