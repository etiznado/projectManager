const controllers = new WeakMap();

function controller(root) {
    let state = controllers.get(root);
    if (state) return state;
    const syncFullscreen = () => {
        const button = root.querySelector('.fullscreen-toggle');
        if (!button) return;
        const active = Boolean(document.fullscreenElement);
        const label = active ? 'Salir de pantalla completa' : 'Entrar en pantalla completa';
        button.dataset.fullscreen = String(active);
        button.setAttribute('aria-pressed', String(active));
        button.setAttribute('aria-label', label);
        button.title = label;
        button.disabled = !document.fullscreenEnabled || typeof document.documentElement.requestFullscreen !== 'function';
    };
    const measure = () => {
        syncFullscreen();
        const reference = root.querySelector('.delivery-size-reference');
        if (state.reference !== reference) {
            if (state.reference) state.observer.unobserve(state.reference);
            state.reference = reference;
            if (reference) state.observer.observe(reference);
        }
        if (reference) {
            const height = `${Math.ceil(reference.getBoundingClientRect().height)}px`;
            if (root.style.getPropertyValue('--two-project-height') !== height)
                root.style.setProperty('--two-project-height', height);
        } else if (root.style.getPropertyValue('--two-project-height')) {
            root.style.removeProperty('--two-project-height');
        }
        const track = root.querySelector('.initiative-track');
        const card = root.querySelector('.initiative-card.selected');
        const detail = root.querySelector('#initiative-detail');
        if (!track || !card || !detail) { root.dataset.pointerVisible = 'false'; return; }
        const bounds = root.getBoundingClientRect();
        const rail = track.getBoundingClientRect();
        const selected = card.getBoundingClientRect();
        const center = selected.left + selected.width / 2;
        const finalRow = getComputedStyle(track).gridAutoFlow !== 'row' || rail.bottom - selected.bottom < 12;
        root.dataset.pointerVisible = String(finalRow && center > rail.left + 12 && center < rail.right - 12);
        root.style.setProperty('--pointer-x', `${center - bounds.left}px`);
        root.style.setProperty('--pointer-top', `${selected.bottom - bounds.top - 1}px`);
        root.style.setProperty('--pointer-gap', `${Math.max(0, detail.getBoundingClientRect().top - selected.bottom + 2)}px`);
        const previous = root.querySelector('.previous');
        const next = root.querySelector('.next');
        previous.disabled = track.scrollLeft <= 1;
        next.disabled = track.scrollLeft + track.clientWidth >= track.scrollWidth - 1;
    };
    const schedule = () => { cancelAnimationFrame(state.frame); state.frame = requestAnimationFrame(measure); };
    const toggleFullscreen = event => {
        if (!(event.target instanceof Element) || !event.target.closest('.fullscreen-toggle')) return;
        // Call synchronously from the native click to retain browser user activation.
        try {
            const operation = document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
            Promise.resolve(operation).catch(syncFullscreen);
        } catch { syncFullscreen(); }
    };
    const fullscreenChanged = () => { syncFullscreen(); schedule(); };
    const trap = event => {
        if (event.key !== 'Tab') return;
        const dialog = root.querySelector('[role="dialog"]');
        if (!dialog) return;
        const focusable = [...dialog.querySelectorAll('button:not(:disabled), input:not(:disabled):not([type="hidden"]), [tabindex="0"]')];
        if (!focusable.length) { event.preventDefault(); return; }
        const first = focusable[0], last = focusable.at(-1);
        if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
        else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
    };
    let drag = null;
    let target = null;
    const clearTarget = () => {
        target?.removeAttribute('data-drop-side');
        target = null;
    };
    const endDrag = () => { clearTarget(); drag = null; };
    const itemFrom = event => event.target instanceof Element
        ? event.target.closest('.delivery-activity[data-activity-id]') : null;
    const startDrag = event => {
        const source = itemFrom(event);
        if (!source?.draggable || !event.dataTransfer) return;
        const list = source.parentElement;
        endDrag();
        drag = {
            source, list, personView: list.dataset.personView,
            order: Array.from(list.children, item => Number(item.dataset.activityId))
        };
        event.dataTransfer.effectAllowed = 'move';
        event.dataTransfer.setData('text/plain', source.dataset.activityId);
    };
    const findTarget = event => {
        const item = itemFrom(event);
        return drag && drag.source.draggable && drag.list.dataset.personView === drag.personView &&
            item?.parentElement === drag.list && item !== drag.source ? item : null;
    };
    const afterItem = (event, item) => {
        const rect = item.getBoundingClientRect();
        return event.clientX >= rect.left + rect.width / 2;
    };
    const dragOver = event => {
        const item = findTarget(event);
        clearTarget();
        if (!item) return;
        event.preventDefault();
        if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
        target = item;
        target.dataset.dropSide = afterItem(event, item) ? 'after' : 'before';
    };
    const dragLeave = event => {
        if (target && itemFrom(event) === target && !(event.relatedTarget instanceof Node && target.contains(event.relatedTarget)))
            clearTarget();
    };
    const drop = event => {
        const item = findTarget(event);
        if (item) {
            event.preventDefault();
            const { source, list, order } = drag;
            const insertAfter = afterItem(event, item);
            state.callback.invokeMethodAsync('MoveActivityAsync', Number(list.dataset.projectId),
                Number(source.dataset.activityId), Number(item.dataset.activityId), insertAfter, order).catch(() => {});
        }
        endDrag();
    };
    const dragEvents = { dragstart: startDrag, dragover: dragOver, dragleave: dragLeave, drop, dragend: endDrag };
    state = { frame: 0, schedule, trap, toggleFullscreen, fullscreenChanged, dragEvents, reference: null, observer: new ResizeObserver(schedule) };
    state.observer.observe(root);
    root.addEventListener('scroll', schedule, true);
    root.addEventListener('keydown', trap);
    root.addEventListener('click', toggleFullscreen);
    for (const [event, listener] of Object.entries(dragEvents)) root.addEventListener(event, listener);
    document.addEventListener('fullscreenchange', fullscreenChanged);
    controllers.set(root, state);
    return state;
}

export function update(root, callback) {
    const state = controller(root);
    state.callback = callback;
    state.schedule();
}
export function scroll(root, direction) {
    const track = root.querySelector('.initiative-track');
    if (track) track.scrollBy({ left: direction * track.clientWidth * .85, behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth' });
}
export function openModal(root) {
    controller(root);
    // EditForm includes hidden handler/antiforgery inputs before its visible controls.
    root.querySelector('[role="dialog"] input[type="date"]:not(:disabled)')?.focus({ preventScroll: true });
}
export function restoreFocus(root, controlId) {
    (document.getElementById(controlId) ?? root.querySelector('h1'))?.focus();
}
export function dispose(root) {
    const state = controllers.get(root);
    if (!state) return;
    cancelAnimationFrame(state.frame);
    state.observer.disconnect();
    root.removeEventListener('scroll', state.schedule, true);
    root.removeEventListener('keydown', state.trap);
    root.removeEventListener('click', state.toggleFullscreen);
    for (const [event, listener] of Object.entries(state.dragEvents)) root.removeEventListener(event, listener);
    document.removeEventListener('fullscreenchange', state.fullscreenChanged);
    controllers.delete(root);
}
