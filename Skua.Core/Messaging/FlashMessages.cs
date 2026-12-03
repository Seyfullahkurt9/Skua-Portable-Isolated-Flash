using Skua.Core.Interfaces;
using System.ComponentModel;

namespace Skua.Core.Messaging;

public sealed record FlashChangedMessage<T>(T Flash) where T : IComponent;

public sealed record FlashErrorMessage(Exception Exception, string Function, params object[] Args);

/// <summary>
/// Raised when Flash is hosted out-of-process. The UI reparents the host window
/// instead of adding an in-process ActiveX control.
/// </summary>
public sealed record FlashHostSurfaceMessage(IFlashHostSurface Surface);

/// <summary>Human readable status for the isolated Flash host.</summary>
public sealed record FlashHostStatusMessage(string Status);