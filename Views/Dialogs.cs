using System.Linq;
using System.Windows;

namespace WinForge.Views;

/// <summary>Avisos y confirmaciones con el estilo de la app. Sustituye a <see cref="MessageBox"/> con la misma forma de uso.</summary>
public static class Dialogs
{
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        IReadOnlyDictionary<MessageBoxResult, string>? labels = null, System.Windows.Media.ImageSource? picture = null)
    {
        var app = Application.Current;
        if (app is null)
            return MessageBox.Show(text, caption, buttons, image);

        if (!app.Dispatcher.CheckAccess())
            return app.Dispatcher.Invoke(() => Show(text, caption, buttons, image, labels, picture));

        // Sale sobre la ventana que esté activa (la principal o una secundaria); si la app está oculta en la bandeja, centrado en pantalla.
        var owner = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
            ?? (app.MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized } main ? main : null);

        var dialog = new ThemedDialog(text, caption, buttons, image, owner, labels);
        if (picture is not null)
            dialog.SetPicture(picture);

        dialog.ShowDialog();
        return dialog.Result;
    }
}
