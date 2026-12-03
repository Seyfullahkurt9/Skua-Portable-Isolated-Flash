using AxShockwaveFlashObjects;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using System.Windows;
using System.Windows.Controls;

namespace Skua.WPF.UserControls;

/// <summary>
/// Interaction logic for GameContainerUserControl.xaml
/// </summary>
public partial class GameContainerUserControl : UserControl
{
    private IScriptInterface _bot;
    private IFlashHostSurface? _surface;
    private System.Windows.Forms.Panel? _flashPanel;

    public GameContainerUserControl()
    {
        InitializeComponent();
        _bot = Ioc.Default.GetRequiredService<IScriptInterface>();
        gameContainer.Visibility = Visibility.Hidden;
        WeakReferenceMessenger.Default.Register<GameContainerUserControl, FlashChangedMessage<AxShockwaveFlash>>(this, FlashChanged);
        WeakReferenceMessenger.Default.Register<GameContainerUserControl, FlashHostSurfaceMessage>(this, FlashHostSurfaceChanged);
        Loaded += GameContainer_Loaded;
        Unloaded += GameContainer_Unloaded;
    }

    private void FlashChanged(GameContainerUserControl recipient, FlashChangedMessage<AxShockwaveFlash> message)
    {
        recipient.gameContainer.Child = message.Flash;
    }

    private void FlashHostSurfaceChanged(GameContainerUserControl recipient, FlashHostSurfaceMessage message)
    {
        recipient._surface = message.Surface;

        // The host window lives in another process; put a WinForms panel in the
        // WindowsFormsHost and reparent the host window under it.
        recipient._flashPanel = new System.Windows.Forms.Panel
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            BackColor = System.Drawing.Color.Black
        };

        recipient.gameContainer.Child = recipient._flashPanel;
        recipient._flashPanel.CreateControl();
        recipient._flashPanel.SizeChanged += (_, __) =>
            recipient._surface?.Resize(
                recipient._flashPanel.ClientSize.Width,
                recipient._flashPanel.ClientSize.Height);

        recipient._surface.Attach(recipient._flashPanel.Handle);
        recipient._surface.Resize(
            recipient._flashPanel.ClientSize.Width,
            recipient._flashPanel.ClientSize.Height);
    }

    private void GameContainer_Unloaded(object sender, RoutedEventArgs e)
    {
        try { _surface?.Detach(); } catch { /* ignored */ }
    }

    private void GameContainer_Loaded(object sender, RoutedEventArgs e)
    {
        _bot.Flash.FlashCall += LoadingFlash;
        _bot.Flash.InitializeFlash();
        Loaded -= GameContainer_Loaded;
    }

    private void LoadingFlash(string function, params object[] args)
    {
        if (function == "loaded")
        {
            LoadingBar.Visibility = Visibility.Hidden;
            gameContainer.Visibility = Visibility.Visible;
            _bot.Flash.FlashCall -= LoadingFlash;
        }
    }
}