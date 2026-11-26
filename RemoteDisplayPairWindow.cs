using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Services.RemoteDisplay;

using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;

namespace Kil0bitSystemMonitor
{
    /// <summary>
    /// "OPPO A31 wants to show this PC's status — Pair?" A phone only asks; the code appears after
    /// the owner clicks Pair, in large digits, until it is used or runs out.
    /// </summary>
    public sealed class RemoteDisplayPairWindow : Window
    {
        private static readonly Color Cyan = Color.FromRgb(0x3F, 0xD2, 0xE4);
        private readonly RemoteDisplayHost _host;
        private readonly PairingRequest _request;
        private readonly DispatcherTimer _tick;
        private readonly StackPanel _stack = new() { Margin = new Thickness(16, 13, 16, 13) };
        private DateTime _codeShownAt;

        private RemoteDisplayPairWindow(RemoteDisplayHost host, PairingRequest request)
        {
            _host = host;
            _request = request;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            SizeToContent = SizeToContent.WidthAndHeight;
            ShowActivated = false;
            Title = UiText.Tr("Pair a phone or tablet");
            Content = Card();
            ShowRequest();

            Loaded += (s, e) => { ToastStack.Restack(); ToastStack.PlayEntrance(this); };
            _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _tick.Tick += (s, e) => Refresh();
            _tick.Start();
            Closed += (s, e) => { _tick.Stop(); ToastStack.Remove(this); };
        }

        public static void ShowFor(RemoteDisplayHost host, PairingRequest request)
        {
            ToastStack.CloseAll<RemoteDisplayPairWindow>();
            var window = Create(host, request);
            ToastStack.Add(window, 1);
            window.Show();
        }

        /// <summary>Builds the notice without showing it; tests use this.</summary>
        internal static RemoteDisplayPairWindow Create(RemoteDisplayHost host, PairingRequest request) => new(host, request);

        internal string? ShownCode { get; private set; }

        internal void ClickPair()
        {
            if (!_host.Pairing.Accept(_request.DeviceId))
            {
                Close();
                return;
            }
            ShowCode();
        }

        internal void ClickNotNow()
        {
            _host.Pairing.Decline(_request.DeviceId);
            Close();
        }

        private void ShowRequest()
        {
            _stack.Children.Clear();
            _stack.Children.Add(Heading());
            _stack.Children.Add(Headline(UiText.Format("{0} wants to show this PC's status", _request.DeviceName)));
            _stack.Children.Add(Body(_request.Address.Length > 0
                ? UiText.Format("From {0}. Pair only if this is your phone or tablet.", _request.Address)
                : UiText.Tr("Pair only if this is your phone or tablet.")));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(ToastButton.Create(UiText.Tr("Pair"), Cyan, primary: true, Color.FromRgb(0x04, 0x22, 0x26), ClickPair));
            buttons.Children.Add(ToastButton.Create(UiText.Tr("Not now"), Cyan, primary: false, Colors.White, ClickNotNow));
            _stack.Children.Add(buttons);
        }

        private void ShowCode()
        {
            ShownCode = _host.Pairing.CurrentCode;
            _codeShownAt = DateTime.UtcNow;
            _stack.Children.Clear();
            _stack.Children.Add(Heading());
            _stack.Children.Add(Body(UiText.Format("Type this code on {0}:", _request.DeviceName)));
            _stack.Children.Add(new TextBlock
            {
                Text = ShownCode is { Length: 6 } code ? code[..3] + " " + code[3..] : "",
                FontSize = 34,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = new SolidColorBrush(Cyan),
                Margin = new Thickness(0, 2, 0, 2),
            });
            _stack.Children.Add(Body(UiText.Tr("The code works for 2 minutes.")));
            if (_host.CheckCode is { } check)
                _stack.Children.Add(Body(UiText.Format("The device must show the check code {0}. If it shows another, click Cancel.", check)));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(ToastButton.Create(UiText.Tr("Cancel"), Cyan, primary: false, Colors.White, ClickNotNow));
            _stack.Children.Add(buttons);
        }

        /// <summary>Closes once the request ended, the code was used, or it ran out.</summary>
        private void Refresh()
        {
            if (ShownCode == null)
            {
                if (!_host.Pairing.IsWaiting(_request)) Close();
                return;
            }
            if (_host.Pairing.CurrentCode == null || DateTime.UtcNow - _codeShownAt > DisplayPairing.CodeLifetime) Close();
        }

        private UIElement Card() => new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xFA, 0x0F, 0x16, 0x1A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x77, Cyan.R, Cyan.G, Cyan.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = _stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.5, Color = Colors.Black },
        };

        private static UIElement Heading()
        {
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            heading.Children.Add(new TextBlock
            {
                Text = "",
                FontFamily = new FontFamily(UiGlyphs.FontStack),
                FontSize = 11,
                Foreground = new SolidColorBrush(Cyan),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            heading.Children.Add(new TextBlock
            {
                Text = UiText.Tr("Phone & tablet display"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Sarabun, /MicaStats;component/Assets/Fonts/#Sarabun, Tahoma, Segoe UI"),
                Foreground = new SolidColorBrush(Cyan),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return heading;
        }

        private static TextBlock Headline(string text) => new()
        {
            Text = text,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Sarabun, /MicaStats;component/Assets/Fonts/#Sarabun, Tahoma, Segoe UI"),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300,
        };

        private static TextBlock Body(string text) => new()
        {
            Text = text,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xE9, 0xED, 0xF2)),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300,
            Margin = new Thickness(0, 3, 0, 10),
        };
    }
}
