using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinForge.Localization;

namespace WinForge.Views;

/// <summary>Cuadro de aviso o confirmación con el estilo de la app. Se usa a través de <see cref="Dialogs"/>.</summary>
public partial class ThemedDialog : Window
{
    private readonly MessageBoxResult _closeResult;

    /// <param name="labels">Textos propios para los botones (Yes, No, Cancel…); los que no se indiquen usan el texto estándar.</param>
    public ThemedDialog(string text, string caption, MessageBoxButton buttons, MessageBoxImage image, Window? owner,
        IReadOnlyDictionary<MessageBoxResult, string>? labels = null)
    {
        InitializeComponent();

        Title = caption;
        Bar.Title = caption;
        MessageText.Text = text;

        if (owner is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        ApplyIcon(image);

        // Resultado si se cierra con la X o con Esc: lo "seguro" (No / Cancelar / Aceptar).
        (_closeResult, var list) = buttons switch
        {
            MessageBoxButton.YesNo => (MessageBoxResult.No, new[] { (MessageBoxResult.Yes, "Common.Yes", true), (MessageBoxResult.No, "Common.No", false) }),
            MessageBoxButton.YesNoCancel => (MessageBoxResult.Cancel, new[] { (MessageBoxResult.Yes, "Common.Yes", true), (MessageBoxResult.No, "Common.No", false), (MessageBoxResult.Cancel, "Common.Cancel", false) }),
            MessageBoxButton.OKCancel => (MessageBoxResult.Cancel, new[] { (MessageBoxResult.OK, "Common.Ok", true), (MessageBoxResult.Cancel, "Common.Cancel", false) }),
            _ => (MessageBoxResult.OK, new[] { (MessageBoxResult.OK, "Common.Ok", true) }),
        };

        Result = _closeResult;
        foreach (var (result, key, primary) in list)
        {
            var button = new Button
            {
                Style = (Style)FindResource(primary ? "Button.Accent" : "Button.Ghost"),
                MinWidth = 96,
                Padding = new Thickness(18, 8, 18, 8),
                Margin = new Thickness(10, 0, 0, 0),
                Content = labels is not null && labels.TryGetValue(result, out var custom) ? custom : LocalizationManager.T(key),
                IsDefault = primary,
                IsCancel = result == _closeResult && !primary,
            };
            button.Click += (_, _) =>
            {
                Result = result;
                Close();
            };
            ButtonPanel.Children.Add(button);
        }

        // "Aceptar" como única opción también se cierra con Esc.
        if (list.Length == 1 && ButtonPanel.Children[0] is Button only)
            only.IsCancel = true;

        Loaded += (_, _) => ((Button?)ButtonPanel.Children.OfType<Button>().FirstOrDefault(b => b.IsDefault))?.Focus();
    }

    public MessageBoxResult Result { get; private set; }

    /// <summary>Muestra una imagen debajo del mensaje.</summary>
    public void SetPicture(ImageSource picture)
    {
        Picture.Source = picture;
        Picture.Visibility = Visibility.Visible;
    }

    private void ApplyIcon(MessageBoxImage image)
    {
        // Warning, Error, Question e Information tienen su glifo y color; sin icono se oculta el círculo.
        var (glyph, brushKey) = image switch
        {
            MessageBoxImage.Warning => ("", "Brush.Warn"),
            MessageBoxImage.Error => ("", "Brush.Bad"),
            MessageBoxImage.Question => ("", "Brush.AccentSoft"),
            MessageBoxImage.Information => ("", "Brush.AccentSoft"),
            _ => (string.Empty, "Brush.AccentSoft"),
        };

        if (glyph.Length == 0)
        {
            IconBox.Visibility = Visibility.Collapsed;
            return;
        }

        var brush = (SolidColorBrush)FindResource(brushKey);
        IconGlyph.Text = glyph;
        IconGlyph.Foreground = brush;
        IconBox.Background = new SolidColorBrush(Color.FromArgb(0x2A, brush.Color.R, brush.Color.G, brush.Color.B));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Ctrl+C copia el texto del aviso (útil con errores).
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            try { Clipboard.SetText(MessageText.Text); } catch (Exception) { /* portapapeles ocupado: se ignora */ }
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
