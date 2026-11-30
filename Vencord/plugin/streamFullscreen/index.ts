import { definePluginSettings } from "@api/Settings";
import definePlugin, { OptionType, PluginNative } from "@utils/types";
import { PopoutWindowStore } from "@webpack/common";

const Native = VencordNative.pluginHelpers.StreamFullscreen as PluginNative<typeof import("./native")>;

const settings = definePluginSettings({
    doubleClick: {
        type: OptionType.BOOLEAN,
        description: "Doble clic sobre la transmisión para pantalla completa (experimental: Discord reconstruye la transmisión con cada clic y a veces no llega a detectarlo; mejor usar el botón o la tecla)",
        default: false
    },
    showButton: {
        type: OptionType.BOOLEAN,
        description: "Mostrar un botón de pantalla completa abajo a la derecha de la transmisión",
        default: true
    },
    hideChatBubbles: {
        type: OptionType.BOOLEAN,
        description: "Ocultar las burbujas del chat que se ven sobre la transmisión en pantalla completa",
        default: true
    },
    hotkey: {
        type: OptionType.STRING,
        description: "Tecla para pantalla completa (vacío = desactivada). Se usa con el cursor sobre la transmisión o cuando hay una sola visible.",
        default: "f"
    }
});

// Se usan atributos (y no clases) porque React reescribe "class" cuando vuelve a dibujar el elemento y borraría la nuestra.
const ATTR_TARGET = "data-vgc-fs";
const ATTR_HIDE = "data-vgc-hide";
const ATTR_BTN = "data-vgc-btn";
const ATTR_IDLE = "data-vgc-idle";
const STYLE_ID = "vgc-stream-fs-style";

const CSS = `
[${ATTR_TARGET}]:fullscreen { background: #000 !important; }
[${ATTR_TARGET}]:fullscreen video { width: 100% !important; height: 100% !important; object-fit: contain !important; }
html[${ATTR_HIDE}] [class*="chatToasts"] { display: none !important; }
[${ATTR_IDLE}], [${ATTR_IDLE}] * { cursor: none !important; }
button[${ATTR_BTN}] {
    position: absolute; z-index: 20; width: 32px; height: 32px; padding: 0; border: 0; border-radius: 8px;
    display: flex; align-items: center; justify-content: center; cursor: pointer; color: #fff;
    background: rgba(0, 0, 0, .65); opacity: 0; pointer-events: none;
}
button[${ATTR_BTN}][data-show] { opacity: var(--vgc-o, 1); pointer-events: auto; }
button[${ATTR_BTN}]:hover { background: rgba(0, 0, 0, .9); }
button[${ATTR_BTN}] svg { width: 20px; height: 20px; fill: currentColor; }
`;

const ICON_ENTER = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 3h6v2H5v4H3V3zm18 0v6h-2V5h-4V3h6zM3 21v-6h2v4h4v2H3zm18 0h-6v-2h4v-4h2v6z"/></svg>';
const ICON_EXIT = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M9 3v6H3V7h4V3h2zm6 0h2v4h4v2h-6V3zM3 15h6v6H7v-4H3v-2zm12 0h6v2h-4v4h-2v-6z"/></svg>';

interface DocState {
    /** Contenedor de la transmisión que está en pantalla completa (o cuya ventana lo está) */
    target?: HTMLElement;
}

interface Attached {
    remove: () => void;
}

// Documentos (ventana principal + ventanas separadas) a los que ya les pusimos listeners
const attached = new Map<Document, Attached>();
// Documentos donde estamos usando la pantalla completa nativa de la ventana (ventana separada)
const nativeFullscreen = new WeakSet<Document>();
// Menús/popouts de Discord que movimos dentro del contenedor mientras dura la pantalla completa
const movedLayers = new WeakMap<Document, { el: Element; parent: Node; next: Node | null; }[]>();
const states = new WeakMap<Document, DocState>();

const CONTROLS = "button, [role=button], [role=slider], [class*=volume i]";
const BUTTONS = "button, [role=button], [role=slider]";

function isInteractive(el: Element | null) {
    return !!el?.closest("button, [role=button], input, textarea, select, a, [contenteditable=true]");
}

// La ventanita flotante de la transmisión ("pictureInPicture_…", cuando estás viendo otra pantalla) no es el stage: Discord la maneja
// a su manera (con doble clic te lleva al stage), así que el plugin no interviene ahí.
function isFloating(video: Element) {
    return !!video.closest('[class*="pictureInPicture"]');
}

function visibleVideos(doc: Document) {
    return [...doc.querySelectorAll("video")].filter(v => {
        if (isFloating(v)) return false;
        const r = v.getBoundingClientRect();
        return r.width > 120 && r.height > 80;
    });
}

function videoAtPoint(doc: Document, x: number, y: number) {
    return doc.elementsFromPoint(x, y).find((e): e is HTMLVideoElement => e instanceof HTMLVideoElement && !isFloating(e)) ?? null;
}

function biggestVideo(doc: Document) {
    return visibleVideos(doc).sort((a, b) => {
        const ra = a.getBoundingClientRect(), rb = b.getBoundingClientRect();
        return rb.width * rb.height - ra.width * ra.height;
    })[0] ?? null;
}

/**
 * Busca el contenedor de la transmisión que incluye la HUD de Discord (nombre, volumen, menú…):
 * sube desde el <video> mientras el contenedor siga siendo del tamaño del video y no tenga otros videos.
 */
function findHudContainer(video: HTMLVideoElement): HTMLElement {
    // En Discord, el "tile" de la transmisión (video + nombre + botones de volumen/opciones + indicador "En directo")
    // es el elemento con clase "tileChild_…". Es estable, a diferencia de los contenedores de más arriba, que Discord reconstruye.
    const tile = video.closest<HTMLElement>('[class*="tileChild_"]');
    if (tile) return tile;

    const vr = video.getBoundingClientRect();

    const climb = (tolerance: number) => {
        let best: HTMLElement | null = null;
        let el = video.parentElement;
        for (let i = 0; el && el !== el.ownerDocument.body && i < 10; i++, el = el.parentElement) {
            const r = el.getBoundingClientRect();
            if (r.width > vr.width * tolerance || r.height > vr.height * tolerance) break;
            // Un contenedor sin tamaño (p. ej. el de una capa de Discord) en pantalla completa se vería vacío
            if (r.width < vr.width * 0.5 || r.height < vr.height * 0.5) continue;
            if (el.querySelectorAll("video").length > 1) break;
            best = el;
        }
        return best;
    };

    const tight = climb(1.2);
    if (tight?.querySelector(CONTROLS)) return tight;

    // Si no se vio ningún control, se permite un contenedor algo más grande (p. ej. con barras negras alrededor)
    const loose = climb(2);
    return loose?.querySelector(CONTROLS) ? loose : tight ?? video.parentElement ?? video;
}

// ---------------------------------------------------------------- menús y popouts de Discord

// Los menús (clic derecho, volumen…), los popouts y los tooltips de Discord se dibujan fuera de la transmisión;
// en pantalla completa solo se ve lo que está dentro del elemento, así que se meten dentro mientras dura.
function moveLayersInto(doc: Document, target: Element) {
    const moved = movedLayers.get(doc) ?? [];
    movedLayers.set(doc, moved);

    // "layerContainer…": tooltips, popouts y burbujas; "#popover-portal": menús de clic derecho (volumen de la transmisión, etc.)
    for (const el of doc.querySelectorAll('[class*="layerContainer"], #popover-portal')) {
        if (target.contains(el) || !el.parentNode) continue;
        moved.push({ el, parent: el.parentNode, next: el.nextSibling });
        target.appendChild(el);
    }
}

function restoreLayers(doc: Document) {
    const moved = movedLayers.get(doc);
    if (!moved) return;
    movedLayers.delete(doc);

    for (const { el, parent, next } of moved.reverse()) {
        try {
            parent.insertBefore(el, next && next.parentNode === parent ? next : null);
        } catch {
            parent.appendChild(el);
        }
    }
}

// ---------------------------------------------------------------- burbujas del chat

// Discord dibuja las burbujas del chat ("chatToasts_…") dentro de uno de sus contenedores de capas, no dentro de la transmisión.
// Se ocultan con CSS (html[data-vgc-hide]) mientras la pantalla completa del plugin está activa.
function enterState(doc: Document, target: HTMLElement) {
    states.set(doc, { target });
    if (settings.store.hideChatBubbles) doc.documentElement.setAttribute(ATTR_HIDE, "");
}

function leaveState(doc: Document) {
    states.delete(doc);
    doc.documentElement.removeAttribute(ATTR_HIDE);
    doc.querySelectorAll(`[${ATTR_IDLE}]`).forEach(el => el.removeAttribute(ATTR_IDLE));
}

// ---------------------------------------------------------------- entrar / salir

async function toggleFullscreen(win: Window, video: HTMLVideoElement | null) {
    const doc = win.document;

    // Salir (solo si es la nuestra: el botón de pantalla completa de Discord pone toda la app, y desde ahí se puede entrar en la nuestra)
    if (doc.fullscreenElement?.hasAttribute(ATTR_TARGET)) {
        await doc.exitFullscreen().catch(() => { });
        return;
    }
    if (nativeFullscreen.has(doc)) {
        nativeFullscreen.delete(doc);
        leaveState(doc);
        await Native.toggleWindowFullscreen().catch(() => { });
        return;
    }
    if (!video || isFloating(video)) return;

    const container = findHudContainer(video);

    // Ventana separada: la transmisión ya ocupa toda la ventana con su HUD, así que se pone la ventana entera en pantalla completa
    if (win !== window) {
        try {
            if (await Native.toggleWindowFullscreen()) {
                nativeFullscreen.add(doc);
                enterState(doc, container);
                return;
            }
        } catch { /* se prueba con la API estándar */ }
    }

    // Ventana principal: el contenedor con la HUD (no solo el <video>)
    container.setAttribute(ATTR_TARGET, "");
    try {
        await container.requestFullscreen();
    } catch {
        container.removeAttribute(ATTR_TARGET);
        // Respaldo: pantalla completa nativa de la ventana
        const isFs = await Native.toggleWindowFullscreen().catch(() => false);
        if (isFs) {
            nativeFullscreen.add(doc);
            enterState(doc, container);
        }
    }
}

// ---------------------------------------------------------------- listeners por ventana

function attach(win: Window | undefined | null) {
    const doc = win?.document;
    if (!win || !doc || attached.has(doc)) return;

    const style = doc.createElement("style");
    style.id = STYLE_ID;
    style.textContent = CSS;
    (doc.head ?? doc.documentElement).appendChild(style);

    const isFullscreen = () => !!doc.fullscreenElement?.hasAttribute(ATTR_TARGET) || nativeFullscreen.has(doc);

    // ---- cursor: en pantalla completa se esconde tras unos segundos sin mover el mouse (como hace Discord con su HUD)
    let lastMove = Date.now();
    const idleTarget = (): Element | null =>
        doc.fullscreenElement?.hasAttribute(ATTR_TARGET) ? doc.fullscreenElement : nativeFullscreen.has(doc) ? doc.documentElement : null;

    const wakeCursor = () => {
        lastMove = Date.now();
        doc.querySelectorAll(`[${ATTR_IDLE}]`).forEach(el => el.removeAttribute(ATTR_IDLE));
    };

    let emptyTicks = 0;
    const cursorTimer = win.setInterval(() => {
        // Red de seguridad: si lo que está en pantalla completa se queda sin video (Discord cambió de pantalla, terminó la transmisión…)
        // se sale, para no dejar la pantalla en negro.
        const fs = doc.fullscreenElement;
        if (fs?.hasAttribute(ATTR_TARGET)) {
            const r = fs.querySelector("video")?.getBoundingClientRect();
            emptyTicks = !r || r.width < 50 || r.height < 50 ? emptyTicks + 1 : 0;
            if (emptyTicks >= 2) {
                emptyTicks = 0;
                doc.exitFullscreen().catch(() => { });
            }
        } else emptyTicks = 0;

        if (Date.now() - lastMove < 2000) return;
        const target = idleTarget();
        if (target && !target.hasAttribute(ATTR_IDLE)) target.setAttribute(ATTR_IDLE, "");
    }, 250);

    // ---- botón de pantalla completa (abajo a la derecha de la transmisión)
    let button: HTMLButtonElement | null = null;
    let buttonVideo: HTMLVideoElement | null = null;
    let syncFrame = 0; // bucle que copia la opacidad de la HUD de Discord, cuadro a cuadro

    const ensureButton = () => {
        if (button) return button;
        const b = doc.createElement("button");
        b.type = "button";
        b.setAttribute(ATTR_BTN, "");
        const stop = (e: Event) => e.stopPropagation();
        b.addEventListener("click", e => {
            e.stopPropagation();
            e.preventDefault();
            toggleFullscreen(win, buttonVideo);
            win.setTimeout(placeButton, 150);
        });
        // Que Discord no reaccione (enfocar, doble clic, menú) al tocar nuestro botón
        for (const type of ["mousedown", "mouseup", "dblclick", "contextmenu", "pointerdown"]) b.addEventListener(type, stop);
        button = b;
        return b;
    };

    const placeButton = () => {
        if (!button || !buttonVideo?.isConnected) return;

        const tile = (doc.fullscreenElement?.hasAttribute(ATTR_TARGET) ? doc.fullscreenElement : states.get(doc)?.target) as HTMLElement | undefined
            ?? findHudContainer(buttonVideo);

        // El botón se mete dentro del contenedor de la HUD de Discord ("overlayContainer_…"). Si estuviera fuera, Discord
        // entendería que el mouse salió de su HUD al pasar sobre el botón y escondería sus botones (Opciones, Silenciar).
        const host = tile.querySelector<HTMLElement>('[class*="overlayContainer_"]') ?? tile;
        if (win.getComputedStyle(host).position === "static") host.style.position = "relative";
        if (button.parentElement !== host) host.appendChild(button);

        // Se coloca justo a la izquierda de los botones que ya tiene la HUD en la esquina inferior derecha
        const tr = tile.getBoundingClientRect();
        const hr = host.getBoundingClientRect();
        let leftEdge = hr.right - 72;
        let bottomEdge = hr.bottom;
        for (const el of tile.querySelectorAll<HTMLElement>(BUTTONS)) {
            if (el === button) continue;
            const r = el.getBoundingClientRect();
            if (r.width < 8 || r.height < 8) continue;
            if (r.left > tr.left + tr.width * 0.5 && r.top > tr.top + tr.height * 0.6) {
                leftEdge = Math.min(leftEdge, r.left);
                bottomEdge = Math.max(bottomEdge, r.bottom);
            }
        }

        button.style.right = `${Math.max(0, hr.right - leftEdge + 8)}px`;
        button.style.bottom = `${Math.max(0, hr.bottom - bottomEdge)}px`;
        button.style.left = "auto";
        button.style.top = "auto";

        const fs = isFullscreen();
        button.innerHTML = fs ? ICON_EXIT : ICON_ENTER;
        button.title = fs ? "Salir de pantalla completa" : "Pantalla completa";
    };

    const hideButton = () => {
        button?.removeAttribute("data-show");
        win.cancelAnimationFrame(syncFrame);
        syncFrame = 0;
    };

    // Opacidad real con la que se ve la HUD de Discord (Opciones, Silenciar…): aparece con un fundido al mover el mouse y se
    // desvanece sola tras unos segundos quieto. null = no hay botones de Discord que copiar.
    const discordHudOpacity = (): number | null => {
        const container = button?.parentElement;
        if (!container) return null;
        const hud = [...container.querySelectorAll("button")].find(b => b !== button);
        if (!hud) return null;
        if (hud.getBoundingClientRect().width === 0) return 0;

        let opacity = 1;
        for (let el: Element | null = hud; el && el !== container; el = el.parentElement) {
            const cs = win.getComputedStyle(el);
            if (cs.visibility === "hidden" || cs.display === "none") return 0;
            opacity *= parseFloat(cs.opacity);
        }
        return opacity;
    };

    let lastActivity = 0;
    let lastX = 0, lastY = 0, lastKeepAlive = 0, nudge = 1;

    // Mientras el mouse descansa sobre nuestro botón, Discord no se entera (no es parte de su HUD) y la desvanece por inactividad.
    // Se le avisa con un movimiento de mouse sobre la transmisión, igual que si el mouse estuviera sobre sus propios botones.
    const keepDiscordHudAlive = () => {
        const now = Date.now();
        if (!button?.matches(":hover") || button.closest('[class*="overlayContainer_"]')) return;

        lastActivity = now;
        if (now - lastKeepAlive < 400) return;
        lastKeepAlive = now;

        // Discord ignora un movimiento que llega en la misma posición que el anterior, así que se alterna ±1 píxel
        nudge = -nudge;
        const x = lastX + nudge;
        button.parentElement?.dispatchEvent(new MouseEvent("mousemove", {
            bubbles: true, cancelable: true, view: win,
            clientX: x, clientY: lastY, screenX: x + win.screenX, screenY: lastY + win.screenY, movementX: nudge, movementY: 0
        }));
    };

    const syncButton = () => {
        if (!button) return;
        keepDiscordHudAlive();
        const idle = Date.now() - lastActivity;
        const hud = discordHudOpacity();

        if (hud === null) {
            // Sin HUD de Discord que copiar: se va tras un rato sin mover el mouse
            if (idle > 2500) hideButton();
            return;
        }

        // El margen inicial es para darle tiempo a la HUD de empezar a aparecer
        if (hud < 0.02 && idle > 300) {
            hideButton();
            return;
        }
        button.style.setProperty("--vgc-o", String(hud));
    };

    const showButton = (video: HTMLVideoElement) => {
        if (!settings.store.showButton) return;
        buttonVideo = video;
        ensureButton();
        placeButton();
        lastActivity = Date.now();
        button?.setAttribute("data-show", "");
        syncButton();

        // Se comporta igual que la HUD de Discord: copia su opacidad en todo momento
        if (!syncFrame) {
            const loop = () => {
                syncFrame = 0;
                syncButton();
                if (button?.hasAttribute("data-show")) syncFrame = win.requestAnimationFrame(loop);
            };
            syncFrame = win.requestAnimationFrame(loop);
        }
    };

    let moveFrame = 0;
    const onMouseMove = (e: MouseEvent) => {
        if (e.isTrusted) {
            lastX = e.clientX;
            lastY = e.clientY;
        }
        wakeCursor();
        if (!settings.store.showButton || moveFrame) return;
        moveFrame = win.requestAnimationFrame(() => {
            moveFrame = 0;
            // "Dentro de la transmisión" es todo el recuadro de Discord (con sus franjas negras y los botones de abajo), no solo la imagen
            const hit = doc.elementsFromPoint(e.clientX, e.clientY);
            const tile = hit.find(el => el.matches('[class*="tileChild_"]'));
            const video = tile?.querySelector("video") ?? hit.find((el): el is HTMLVideoElement => el instanceof HTMLVideoElement) ?? null;
            if (video && isFloating(video)) { hideButton(); return; }
            // Fuera de la transmisión desaparece al instante, como la HUD de Discord
            if (video) showButton(video);
            else hideButton();
        });
    };

    const onMouseLeave = () => hideButton();

    // ---- doble clic y teclado
    const onDblClick = (e: MouseEvent) => {
        if (!settings.store.doubleClick) return;
        if (isInteractive(e.target as Element)) return;
        const video = videoAtPoint(doc, e.clientX, e.clientY);
        if (video) toggleFullscreen(win, video);
    };

    const onKeyDown = (e: KeyboardEvent) => {
        wakeCursor();
        if (e.ctrlKey || e.altKey || e.metaKey) return;

        // Esc no sale de la pantalla completa nativa de la ventana, así que se hace a mano
        if (e.key === "Escape" && nativeFullscreen.has(doc)) {
            e.preventDefault();
            toggleFullscreen(win, null);
            return;
        }

        const key = settings.store.hotkey?.trim().toLowerCase();
        if (!key || e.key.toLowerCase() !== key || e.repeat) return;
        if (isInteractive(doc.activeElement)) return;

        const hovered = doc.querySelector<HTMLVideoElement>("video:hover");
        const video = hovered ?? biggestVideo(doc);
        if (!video && !isFullscreen()) return;

        e.preventDefault();
        toggleFullscreen(win, video);
    };

    const onFullscreenChange = () => {
        wakeCursor();
        const fs = doc.fullscreenElement;
        if (fs?.hasAttribute(ATTR_TARGET)) {
            moveLayersInto(doc, fs);
            enterState(doc, fs as HTMLElement);
        } else if (!nativeFullscreen.has(doc)) {
            restoreLayers(doc);
            leaveState(doc);
            doc.querySelectorAll(`[${ATTR_TARGET}]`).forEach(el => el.removeAttribute(ATTR_TARGET));
        }
        win.setTimeout(placeButton, 150);
    };

    // Si Discord crea otro contenedor de menús mientras estamos en pantalla completa, también se mete dentro
    const layerWatcher = new MutationObserver(() => {
        const fs = doc.fullscreenElement;
        if (fs?.hasAttribute(ATTR_TARGET)) moveLayersInto(doc, fs);
    });
    if (doc.body) layerWatcher.observe(doc.body, { childList: true, subtree: true });

    doc.addEventListener("dblclick", onDblClick, true);
    doc.addEventListener("keydown", onKeyDown, true);
    doc.addEventListener("mousemove", onMouseMove, true);
    doc.documentElement.addEventListener("mouseleave", onMouseLeave);
    doc.addEventListener("fullscreenchange", onFullscreenChange);

    const remove = () => {
        doc.removeEventListener("dblclick", onDblClick, true);
        doc.removeEventListener("keydown", onKeyDown, true);
        doc.removeEventListener("mousemove", onMouseMove, true);
        doc.documentElement.removeEventListener("mouseleave", onMouseLeave);
        doc.removeEventListener("fullscreenchange", onFullscreenChange);
        layerWatcher.disconnect();
        win.cancelAnimationFrame(syncFrame);
        win.clearInterval(cursorTimer);
        doc.querySelectorAll(`[${ATTR_IDLE}]`).forEach(el => el.removeAttribute(ATTR_IDLE));
        restoreLayers(doc);
        leaveState(doc);
        button?.remove();
        doc.querySelectorAll(`[${ATTR_TARGET}]`).forEach(el => el.removeAttribute(ATTR_TARGET));
        style.remove();
    };
    attached.set(doc, { remove });

    // Limpieza cuando se cierra la ventana separada
    if (win !== window) win.addEventListener("pagehide", () => attached.delete(doc), { once: true });
}

function attachAllPopouts() {
    if (!PopoutWindowStore) return;
    for (const key of PopoutWindowStore.getWindowKeys()) attach(PopoutWindowStore.getWindow(key));
}

const onMessage = (event: MessageEvent) => {
    const popout = event.data?.discordPopoutEvent;
    if (popout?.type !== "loaded") return;
    attach(PopoutWindowStore.getWindow(popout.key));
};

export default definePlugin({
    name: "StreamFullscreen",
    description: "Pantalla completa para las transmisiones de canales de escenario (comunidad), en la ventana principal y en ventanas separadas, conservando la HUD de Discord (volumen, clic derecho). Botón abajo a la derecha de la transmisión o tecla F.",
    authors: [{ name: "nachi", id: 0n }],
    settings,

    start() {
        attach(window);
        attachAllPopouts();
        window.addEventListener("message", onMessage);
    },

    stop() {
        window.removeEventListener("message", onMessage);
        attached.forEach(a => a.remove());
        attached.clear();
    }
});
