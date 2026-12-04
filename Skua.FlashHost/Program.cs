using AxShockwaveFlashObjects;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Skua.FlashHost;

/// <summary>
/// Out-of-process host for the bundled Flash ActiveX control.
///
/// The main Skua process starts this executable, connects to the named pipe
/// given on the command line, and reparents this window into its own UI via
/// SetParent. All Flash calls and callbacks cross the process boundary as
/// newline-delimited JSON, so a Flash exploit can only reach this process.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? pipeName = null;
        string? swfPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe":
                    pipeName = i + 1 < args.Length ? args[++i] : null;
                    break;
                case "--swf":
                    swfPath = i + 1 < args.Length ? args[++i] : null;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(pipeName))
            return 2;

        swfPath ??= Path.Combine(AppContext.BaseDirectory, "skua.swf");

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            using NamedPipeServerStream server = new(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            // Wait for the main process to connect before creating the control.
            using (CancellationTokenSource cts = new(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    server.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    return 3;
                }
            }

            using StreamReader reader = new(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            using StreamWriter writer = new(server, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            // The parent process hardens this token (job object + low integrity)
            // before Flash is allowed to load. Wait for that explicit go-ahead so
            // the ActiveX control is never created with the parent's full rights.
            if (!WaitForGo(reader, writer))
                return 0;

            using FlashHostForm form = new(writer, swfPath);

            // Force handle creation so BeginInvoke works before the message loop.
            _ = form.Handle;

            Task readerTask = Task.Run(() => ReadLoop(form, reader));

            Application.Run(form);

            try { readerTask.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignored */ }
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "skua-flashhost.log"),
                    $"{DateTime.Now:O} fatal: {ex}{Environment.NewLine}");
            }
            catch { /* ignored */ }
            return 1;
        }
    }

    private static bool WaitForGo(StreamReader reader, StreamWriter writer)
    {
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!TryParse(line, out int id, out string cmd, out _))
                continue;

            switch (cmd)
            {
                case "go":
                    Reply(writer, id, true, "go", null);
                    return true;

                case "shutdown":
                    Reply(writer, id, true, null, null);
                    return false;

                default:
                    Reply(writer, id, false, null, $"unexpected command '{cmd}' before go");
                    break;
            }
        }

        return false;
    }

    private static void Reply(StreamWriter writer, int id, bool ok, string? result, string? error)
    {
        writer.WriteLine(JsonSerializer.Serialize(new { id, ok, result, error }));
        writer.Flush();
    }

    private static void ReadLoop(FlashHostForm form, StreamReader reader)
    {
        try
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!TryParse(line, out int id, out string cmd, out string? xml))
                    continue;

                switch (cmd)
                {
                    case "shutdown":
                        form.ReplyOk(id, null);
                        form.BeginInvoke(new Action(form.Close));
                        return;

                    case "ping":
                        form.ReplyOk(id, "pong");
                        break;

                    case "call":
                        form.BeginInvoke(new Action(() => form.InvokeCall(id, xml ?? string.Empty)));
                        break;

                    case "focus":
                        form.BeginInvoke(new Action(form.FocusFlash));
                        form.ReplyOk(id, null);
                        break;

                    default:
                        form.ReplyError(id, $"unknown command '{cmd}'");
                        break;
                }
            }
        }
        catch
        {
            // Pipe closed: the main process is gone.
        }
        finally
        {
            try { form.BeginInvoke(new Action(form.Close)); } catch { /* ignored */ }
        }
    }

    private static bool TryParse(string line, out int id, out string cmd, out string? xml)
    {
        id = 0;
        cmd = string.Empty;
        xml = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("id", out JsonElement idElement) ||
                !idElement.TryGetInt32(out id))
                return false;

            cmd = root.TryGetProperty("cmd", out JsonElement cmdElement)
                ? cmdElement.GetString() ?? string.Empty
                : string.Empty;

            if (root.TryGetProperty("xml", out JsonElement xmlElement))
                xml = xmlElement.GetString();

            return cmd.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>WinForms window that owns the AxShockwaveFlash control.</summary>
internal sealed class FlashHostForm : Form
{
    private readonly AxShockwaveFlash _flash;
    private readonly StreamWriter _writer;
    private readonly object _writeLock = new();
    private readonly string _swfPath;

    public FlashHostForm(StreamWriter writer, string swfPath)
    {
        _writer = writer;
        _swfPath = swfPath;

        Text = "Skua Flash Host";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(958, 550);
        BackColor = Color.Black;

        _flash = new AxShockwaveFlash();
        _flash.BeginInit();
        _flash.Name = "flash";
        _flash.Dock = DockStyle.Fill;
        _flash.TabIndex = 0;
        _flash.TabStop = true;
        _flash.FlashCall += OnFlashCall;
        Controls.Add(_flash);

        Shown += OnShown;
    }

    private void OnShown(object? sender, EventArgs e)
    {
        // The main process needs the native handle before it can reparent us.
        SendEvent(new { type = "event", @event = "ready", hwnd = Handle.ToInt64() });

        try
        {
            _flash.EndInit();
            byte[] swf = File.ReadAllBytes(_swfPath);
            using MemoryStream stream = new();
            using BinaryWriter swfWriter = new(stream);
            swfWriter.Write(8 + swf.Length);
            swfWriter.Write(1432769894);
            swfWriter.Write(swf.Length);
            swfWriter.Write(swf);
            swfWriter.Seek(0, SeekOrigin.Begin);
            _flash.OcxState = new AxHost.State(stream, 1, false, null);
        }
        catch (Exception ex)
        {
            SendEvent(new { type = "event", @event = "error", message = ex.ToString() });
            Close();
        }
    }

    private void OnFlashCall(object sender, _IShockwaveFlashEvents_FlashCallEvent e)
    {
        // Ship the raw XML to the main process. We must return quickly:
        // ActionScript's ExternalInterface.call is blocked while this handler runs.
        SendEvent(new { type = "event", @event = "flashCall", request = e.request });
    }

    public void InvokeCall(int id, string xml)
    {
        try
        {
            string? result = _flash.CallFunction(xml);
            ReplyOk(id, result);
        }
        catch (Exception ex)
        {
            ReplyError(id, $"0x{ex.HResult:X8}: {ex.Message}");
        }
    }

    public void ReplyOk(int id, string? result)
    {
        Send(new { id, ok = true, result });
    }

    public void ReplyError(int id, string error)
    {
        Send(new { id, ok = false, error });
    }

    private void SendEvent(object payload)
    {
        Send(payload);
    }

    private void Send(object payload)
    {
        string json = JsonSerializer.Serialize(payload);
        lock (_writeLock)
        {
            try
            {
                _writer.WriteLine(json);
                _writer.Flush();
            }
            catch
            {
                // Main process disappeared; nothing useful to do here.
            }
        }
    }

    private const int WM_SETFOCUS = 0x0007;
    private const int WM_MOUSEACTIVATE = 0x0021;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        // The host window is reparented into Skua's window in another process,
        // so clicking the game area does not make this form (or the ActiveX
        // control) the keyboard focus target. Move focus to Flash on click and
        // whenever the form itself is focused.
        if (m.Msg == WM_MOUSEACTIVATE || m.Msg == WM_SETFOCUS)
        {
            try { BeginInvoke(new Action(FocusFlash)); } catch { /* ignored */ }
        }
    }

    /// <summary>Gives the embedded ActiveX control the keyboard focus.</summary>
    public void FocusFlash()
    {
        if (!_flash.IsHandleCreated)
            return;

        _flash.Select();
        _flash.Focus();
        if (!_flash.Focused)
            SetFocus(_flash.Handle);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _flash.FlashCall -= OnFlashCall; } catch { /* ignored */ }
            try { _flash.Dispose(); } catch { /* ignored */ }
        }
        base.Dispose(disposing);
    }
}
