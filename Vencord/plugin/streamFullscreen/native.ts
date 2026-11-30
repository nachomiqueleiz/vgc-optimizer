import { BrowserWindow, IpcMainInvokeEvent } from "electron";

// Alterna la pantalla completa de la ventana de Discord que tiene el foco.
// Sirve para la transmisión separada (popout), donde requestFullscreen() puede fallar.
export function toggleWindowFullscreen(e: IpcMainInvokeEvent): boolean {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.fromWebContents(e.sender);
    if (!win) return false;

    const next = !win.isFullScreen();
    win.setFullScreen(next);
    return next;
}
