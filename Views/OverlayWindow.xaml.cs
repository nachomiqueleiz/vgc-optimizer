using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using WinForge.ViewModels;

namespace WinForge.Views;

/// <summary>La ventana del overlay: transparente, siempre encima, que no roba el foco al juego y que el ratón atraviesa (salvo en modo mover).</summary>
public partial class OverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    private readonly OverlayModel _model;

    public OverlayWindow(OverlayModel model)
    {
        _model = model;
        InitializeComponent();
        DataContext = model;
        SourceInitialized += (_, _) => ApplyInteractivity();
    }

    /// <summary>Se suelta tras arrastrar el overlay.</summary>
    public event Action? Dragged;

    /// <summary>Doble clic sobre el overlay en modo mover: terminar de colocarlo.</summary>
    public event Action? MoveFinished;

    public bool IsDragging { get; private set; }

    /// <summary>Fuera del modo mover el ratón atraviesa la ventana (no molesta en el juego); en modo mover se puede agarrar.</summary>
    public void ApplyInteractivity()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64() | WsExToolWindow | WsExNoActivate;
        style = _model.IsMoveMode ? style & ~WsExTransparent : style | WsExTransparent;
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style));
        Cursor = _model.IsMoveMode ? Cursors.SizeAll : Cursors.Arrow;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!_model.IsMoveMode)
            return;

        if (e.ClickCount == 2)
        {
            MoveFinished?.Invoke();
            return;
        }

        IsDragging = true;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // El botón ya se había soltado.
        }
        finally
        {
            IsDragging = false;
        }

        Dragged?.Invoke();
    }
}
