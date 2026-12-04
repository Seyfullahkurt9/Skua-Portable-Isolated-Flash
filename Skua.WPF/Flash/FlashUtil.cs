using AxShockwaveFlashObjects;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Utils;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Linq;

namespace Skua.WPF.Flash;

public class FlashUtil : IFlashUtil
{
    public FlashUtil(IMessenger messenger, Lazy<IScriptManager> manager)
    {
        _messenger = messenger;
        _lazyManager = manager;
    }

    private readonly IMessenger _messenger;
    private readonly Lazy<IScriptManager> _lazyManager;
    private AxShockwaveFlash? Flash;
    private RemoteFlashSession? _remote;
    private SynchronizationContext? _uiContext;

    /// <summary>
    /// Flash runs in a separate process (Skua.FlashHost.exe) whenever the host
    /// executable is present next to Skua.exe. Set SKUA_FLASH_HOST=0 to force
    /// the legacy in-process ActiveX path.
    /// </summary>
    private static bool UseIsolatedFlashHost =>
        !string.Equals(Environment.GetEnvironmentVariable("SKUA_FLASH_HOST"), "0", StringComparison.Ordinal) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Skua.FlashHost.exe"));

    public event FlashCallHandler? FlashCall;

    public void InitializeFlash()
    {
        if (UseIsolatedFlashHost)
        {
            InitializeRemoteFlash();
            return;
        }

        try
        {
            if (!EoLHook.IsHooked)
                EoLHook.Hook();

            CleanupOldFlash();

            AxShockwaveFlash flash = new();
            flash.BeginInit();
            flash.Name = "flash";
            flash.Dock = DockStyle.Fill;
            flash.TabIndex = 0;
            flash.FlashCall += CallHandler;

            _messenger.Send<FlashChangedMessage<AxShockwaveFlash>>(new(flash));
            flash.EndInit();
            Flash = flash;
            byte[] swf = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "skua.swf"));
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Write(8 + swf.Length);
            writer.Write(1432769894);
            writer.Write(swf.Length);
            writer.Write(swf);
            writer.Seek(0, SeekOrigin.Begin);
            flash.OcxState = new AxHost.State(stream, 1, false, null);
        }
        catch
        {
            // The bundled Flash ActiveX control is loaded registration-free from
            // Flash\Flash.ocx (see app.manifest). If it cannot be loaded the most
            // likely cause is a missing/corrupt file or a wrong-bitness build.
            if (MessageBox.Show(
                    "The bundled Flash runtime could not be loaded.\r\n\r\n" +
                    "Make sure the Flash\\Flash.ocx file exists next to Skua.exe and that " +
                    "your build matches its bitness (x64 or x86).\r\n\r\n" +
                    "Open the troubleshooting page?",
                    "Flash runtime not available",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Exclamation) == DialogResult.Yes)
                Ioc.Default.GetRequiredService<IProcessService>().OpenLink("https://github.com/auqw/Skua");
            Environment.Exit(0);
        }
        finally
        {
            EoLHook.Unhook();
        }
    }

    private void InitializeRemoteFlash()
    {
        try
        {
            CleanupOldFlash();
            _uiContext = SynchronizationContext.Current;

            string hostExe = Path.Combine(AppContext.BaseDirectory, "Skua.FlashHost.exe");
            string swfPath = Path.Combine(AppContext.BaseDirectory, "skua.swf");

            _remote = RemoteFlashSession.Start(hostExe, swfPath, TimeSpan.FromSeconds(30));
            _remote.FlashCall += OnRemoteFlashCall;
            _remote.HostExited += () => _messenger.Send(
                new FlashErrorMessage(
                    new InvalidOperationException("The isolated Flash host exited unexpectedly."),
                    "FlashHost"));

            _messenger.Send<FlashHostSurfaceMessage>(new(new RemoteFlashSurface(_remote.HostWindowHandle, _remote.RequestFocus)));
            _messenger.Send<FlashHostStatusMessage>(
                new($"Flash is isolated in Skua.FlashHost.exe ({_remote.HardeningStatus})."));
        }
        catch (Exception ex)
        {
            _messenger.Send(new FlashErrorMessage(ex, "InitializeRemoteFlash"));
            MessageBox.Show(
                "The isolated Flash host could not be started.\r\n\r\n" +
                ex.Message + "\r\n\r\n" +
                "Set SKUA_FLASH_HOST=0 to fall back to in-process Flash.",
                "Isolated Flash host",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Environment.Exit(1);
        }
    }

    private void OnRemoteFlashCall(string request)
    {
        if (_uiContext is not null)
            _uiContext.Post(_ => CallHandlerXml(request), null);
        else
            CallHandlerXml(request);
    }

    private void CleanupOldFlash()
    {
        if (_remote is not null)
        {
            try { _remote.Dispose(); } catch { /* ignored */ }
            _remote = null;
        }

        if (Flash == null) return;

        Flash.FlashCall -= CallHandler;

        try
        {
            Flash.Stop();
        }
        catch { /* ignored */ }

        object ocx = null;
        try
        {
            ocx = Flash.GetOcx();
        }
        catch { /* ignored */ }

        Flash.Dispose();
        Flash = null;

        if (ocx != null)
        {
            try
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(ocx);
            }
            catch { /* ignored */ }
        }
    }


    private void CallHandler(object sender, _IShockwaveFlashEvents_FlashCallEvent e)
    {
        CallHandlerXml(e.request);
    }

    private void CallHandlerXml(string request)
    {
        string function;
        object[] args;
        try
        {
            XElement el = XElement.Parse(request);
            function = el.Attribute("name")!.Value;
            args = el.Elements().Select(x => FromFlashXml(x)).ToArray();
        }
        catch (Exception ex)
        {
            _messenger.Send<FlashErrorMessage>(new(ex, "FlashCall"));
            return;
        }

        FlashCallHandler? subscribers = FlashCall;
        if (subscribers is null)
            return;

        // One throwing subscriber must not hide the call from the rest.
        foreach (FlashCallHandler handler in subscribers.GetInvocationList().Cast<FlashCallHandler>())
        {
            try
            {
                handler(function, args);
            }
            catch (Exception ex)
            {
                _messenger.Send<FlashErrorMessage>(new(ex, function, args));
            }
        }
    }

    public string Call(string function, params object[] args)
    {
        return Call<string>(function, args);
    }

    public T Call<T>(string function, params object[] args)
    {
        try
        {
            object o = Call(function, typeof(T), args);
            return o is not null ? (T)o : (T)DefaultProvider.GetDefault<T>(typeof(T));
        }
        catch
        {
            return (T)DefaultProvider.GetDefault<T>(typeof(T));
        }
    }

    public object Call(string function, Type type, params object[] args)
    {
        if (_lazyManager.Value.ShouldExit && Thread.CurrentThread.Name == "Script Thread")
            _lazyManager.Value.ScriptCts?.Token.ThrowIfCancellationRequested();
        try
        {
            StringBuilder req = new StringBuilder().Append($"<invoke name=\"{function}\" returntype=\"xml\">");
            if (args.Length > 0)
            {
                req.Append("<arguments>");
                args.ForEach(o => req.Append(ToFlashXml(o)));
                req.Append("</arguments>");
            }
            req.Append("</invoke>");
            string? result = _remote is not null
                ? _remote.CallFunction(req.ToString())
                : Flash?.CallFunction(req.ToString());
            if (result is null)
            {
                // Flash has nothing to return yet, e.g. before the loader's callbacks exist.
                _messenger.Send<FlashErrorMessage>(new(new InvalidOperationException("Flash returned no result."), function, args));
                return default;
            }
            XElement el = XElement.Parse(result);
            return el is null || el.FirstNode is null ? default : Convert.ChangeType(el.FirstNode.ToString(), type);
        }
        catch (Exception e)
        {
            _messenger.Send<FlashErrorMessage>(new(e, function, args));
            return default;
        }
    }

    public static string ToFlashXml(object o)
    {
        switch (o)
        {
            case null:
                return "<null/>";

            case bool _:
                return $"<{o.ToString()!.ToLower()}/>";

            case double _:
            case float _:
            case long _:
            case int _:
                return $"<number>{o}</number>";

            case ExpandoObject _:
                StringBuilder sb = new StringBuilder().Append("<object>");
                foreach (KeyValuePair<string, object> kvp in (o as IDictionary<string, object>)!)
                    sb.Append($"<property id=\"{kvp.Key}\">{ToFlashXml(kvp.Value)}</property>");
                return sb.Append("</object>").ToString();

            default:
                if (o is Array)
                {
                    StringBuilder _sb = new StringBuilder().Append("<array>");
                    int k = 0;
                    foreach (object el in (o as Array)!)
                        _sb.Append($"<property id=\"{k++}\">{ToFlashXml(el)}</property>");
                    return _sb.Append("</array>").ToString();
                }
                return $"<string>{SecurityElement.Escape(o.ToString())}</string>";
        }
    }

    public object FromFlashXml(XElement el)
    {
        switch (el.Name.ToString())
        {
            case "number":
                return int.TryParse(el.Value, out int i) ? i : float.TryParse(el.Value, out float f) ? f : 0;

            case "true":
                return true;

            case "false":
                return false;

            case "null":
                return null!;

            case "array":
                return el.Elements().Select(e => FromFlashXml(e)).ToArray();

            case "object":
                dynamic d = new ExpandoObject();
                el.Elements().ForEach(e => d[e.Attribute("id")!.Value] = FromFlashXml(e.Elements().First()));
                return d;

            default:
                return el.Value;
        }
    }

    public IFlashObject<T> CreateFlashObject<T>(string path)
    {
        return new FlashObject<T>(Call<int>("lnkCreate", path), this);
    }

    public void Dispose()
    {
        try
        {
            CleanupOldFlash();
        }
        catch { /* ignored */ }
        finally
        {
            EoLHook.Unhook();
        }
    }
}