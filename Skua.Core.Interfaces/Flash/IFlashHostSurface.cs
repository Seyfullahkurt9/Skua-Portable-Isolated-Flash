using System;

namespace Skua.Core.Interfaces;

/// <summary>
/// A handle to a Flash surface that is hosted by a separate process
/// (<c>Skua.FlashHost.exe</c>). The main UI reparents the host window into its
/// own visual tree; all Flash calls go through the host's named-pipe bridge.
/// </summary>
public interface IFlashHostSurface
{
    /// <summary>Native window handle of the Flash host window.</summary>
    IntPtr WindowHandle { get; }

    /// <summary>Reparents the host window under <paramref name="parentHandle"/>.</summary>
    void Attach(IntPtr parentHandle);

    /// <summary>Resizes the host window to the given client size in pixels.</summary>
    void Resize(int width, int height);

    /// <summary>
    /// Gives keyboard focus to the Flash control inside the host process.
    /// Cross-process reparenting does not move the input focus by itself.
    /// </summary>
    void Focus();

    /// <summary>Detaches the host window from its parent.</summary>
    void Detach();
}
