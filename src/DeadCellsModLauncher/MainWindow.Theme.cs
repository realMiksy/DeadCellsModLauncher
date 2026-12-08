using System;
using System.Windows;
using System.Windows.Media;

namespace DcmmInstaller;

/// <summary>Dresses the launcher in the installed game's own artwork.</summary>
public partial class MainWindow
{
    private GameArt? _gameArt;
    private string? _gameArtRoot;

    /// <summary>
    /// Title-screen art behind everything, the game's logo in the header and the game's icon on
    /// the window and taskbar. Stable shows the golden castle title screen, Beta the blood-moon
    /// one, so the branch in use is obvious at a glance. Without a game folder, or if the archive
    /// cannot be read, the launcher keeps its built-in look.
    /// </summary>
    private void ApplyGameTheme()
    {
        try
        {
            if (!string.Equals(_gameArtRoot, _gameRoot, StringComparison.OrdinalIgnoreCase))
            {
                _gameArtRoot = _gameRoot;
                _gameArt = GameArt.TryOpen(_gameRoot);
                WriteLog(_gameArt == null
                    ? "Game artwork not available; using the built-in theme."
                    : "Loaded artwork from " + _gameArt.GameRoot);
            }

            var icon = GameArt.GameIcon(_gameRoot);
            if (icon != null)
            {
                Icon = icon;
                HeaderIcon.Source = icon;
            }

            var art = _gameArt;
            var beta = _branch == ModBranch.Beta;
            var background = art == null ? null : beta
                ? art.Sprite("atlas/titleScreen", "title/Dlcp/titleScreen_DLCP") ?? art.Sprite("atlas/titleScreen", "title/titleScreen")
                : art.Sprite("atlas/titleScreen", "title/titleScreen");
            var castle = beta && art != null ? art.Sprite("atlas/titleScreen", "title/Dlcp/castle_DLCP") : null;
            var logo = art?.Sprite("atlas/titleScreen", "title/logo");

            BackgroundArt.Background = background == null ? null : new ImageBrush(background)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Top
            };
            BackgroundArt.Visibility = background != null ? Visibility.Visible : Visibility.Collapsed;
            BackgroundShade.Visibility = BackgroundArt.Visibility;
            BetaCastleArt.Source = castle;
            BetaCastleArt.Visibility = castle != null ? Visibility.Visible : Visibility.Collapsed;

            if (logo != null)
            {
                GameLogo.Source = logo;
                GameLogo.Visibility = Visibility.Visible;
                GameTitle.Visibility = Visibility.Visible;
                BuiltInTitle.Visibility = Visibility.Collapsed;
            }
            else
            {
                GameLogo.Visibility = Visibility.Collapsed;
                GameTitle.Visibility = Visibility.Collapsed;
                BuiltInTitle.Visibility = Visibility.Visible;
            }

            // Accent follows the art: the logo's cyan on Stable, the blood moon's red on Beta.
            var accent = beta ? Color.FromRgb(0xF0, 0x4A, 0x4A) : Color.FromRgb(0x54, 0xC8, 0xE8);
            Application.Current.Resources["AccentBrush"] = new SolidColorBrush(accent);
        }
        catch (Exception ex)
        {
            WriteLog("Applying the game theme failed: " + ex.Message);
        }
    }
}
