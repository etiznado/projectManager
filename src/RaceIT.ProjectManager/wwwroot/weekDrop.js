export function containsPoint(element, x, y) {
    if (!element?.isConnected) return false;
    return rectContainsPoint(element.getBoundingClientRect(), x, y);
}

function rectContainsPoint(rect, x, y) {
    return x >= rect.left && x < rect.right && y >= rect.top && y < rect.bottom;
}

const controllers = new WeakMap();
const sourceSelector = '[data-week-drag][draggable="true"]';
const laneSelector = '.timeline-day[data-date]';

export function attachWeekDrag(workspace) {
    if (!workspace?.isConnected || controllers.has(workspace)) return;
    const lifetime = new AbortController();
    const listeners = { capture: true, signal: lifetime.signal };
    const state = { lifetime, pointer: null, active: null, preview: null, released: null };
    controllers.set(workspace, state);

    function within(target, selector) {
        const element = target?.closest?.(selector);
        return element && workspace.contains(element) ? element : null;
    }

    workspace.addEventListener("pointerdown", event => {
        const source = event.button === 0 ? within(event.target, sourceSelector) : null;
        state.pointer = source ? { source, offset: grabOffset(source, event.clientY) } : null;
    }, listeners);
    workspace.addEventListener("pointerup", () => { state.pointer = null; }, listeners);
    workspace.addEventListener("dragstart", event => {
        const source = within(event.target, sourceSelector);
        const pointer = state.pointer;
        reset(workspace, state);
        if (!source) return;
        state.active = {
            source: source.dataset.weekDrag,
            version: workspace.dataset.weekVersion,
            offset: pointer?.source === source ? pointer.offset : grabOffset(source, event.clientY),
            prepared: source.dataset.weekPrepared === "true",
            sameDay: source.dataset.weekSameDay
        };
    }, listeners);
    workspace.addEventListener("dragover", event => {
        const lane = within(event.target, laneSelector);
        const active = state.active;
        if (!lane || !active || active.version !== workspace.dataset.weekVersion ||
            (active.sameDay && active.sameDay !== lane.dataset.date)) {
            clearGuide(workspace, state);
            return;
        }
        const rect = lane.getBoundingClientRect();
        const scale = Number(lane.dataset.pixelsPerHour);
        if (!(scale > 0) || !rectContainsPoint(rect, event.clientX, event.clientY)) {
            clearGuide(workspace, state);
            return;
        }

        event.preventDefault();
        const quarter = Math.max(0, Math.round((event.clientY - rect.top - active.offset) * 4 / scale));
        const minutes = quarter * 15;
        state.preview = { lane, active, scale, minutes: active.prepared ? null : minutes };
        if (!active.prepared) {
            const guide = workspace.querySelector("[data-week-drop-guide]");
            if (guide) {
                const chart = guide.parentElement.getBoundingClientRect();
                guide.style.left = `${rect.left - chart.left}px`;
                guide.style.top = `${rect.top - chart.top + quarter * scale / 4}px`;
                guide.style.width = `${rect.width}px`;
                guide.hidden = false;
            }
        }
    }, listeners);
    workspace.addEventListener("dragleave", event => {
        const lane = state.preview?.lane;
        if (!lane || lane.contains(event.relatedTarget)) return;
        if (!containsPoint(lane, event.clientX, event.clientY)) clearGuide(workspace, state);
    }, listeners);
    workspace.addEventListener("drop", event => {
        const lane = within(event.target, laneSelector);
        const preview = state.preview;
        if (lane && state.active) event.preventDefault();
        state.released = lane && preview?.lane === lane && preview.active === state.active &&
            preview.active.version === workspace.dataset.weekVersion &&
            preview.scale === Number(lane.dataset.pixelsPerHour) && containsPoint(lane, event.clientX, event.clientY)
            ? { ...preview, x: event.clientX, y: event.clientY }
            : null;
        clearGuide(workspace, state);
        state.active = null;
    }, listeners);
    workspace.addEventListener("dragend", () => {
        clearGuide(workspace, state);
        state.active = null;
        state.pointer = null;
    }, listeners);
    workspace.addEventListener("keydown", event => {
        if (event.key === "Escape") reset(workspace, state);
    }, listeners);
}

export function consumeWeekDrop(workspace, source, date, version, x, y) {
    const state = controllers.get(workspace);
    const drop = state?.released;
    if (!drop || drop.active.source !== source || drop.active.version !== version ||
        workspace.dataset.weekVersion !== version || !drop.lane.isConnected ||
        !workspace.contains(drop.lane) || drop.lane.dataset.date !== date ||
        drop.x !== x || drop.y !== y) return null;
    state.released = null;
    return { minutes: drop.minutes };
}

export function cancelWeekDrag(workspace) {
    const state = controllers.get(workspace);
    if (state) reset(workspace, state);
}

export function detachWeekDrag(workspace) {
    cancelWeekDrag(workspace);
    controllers.get(workspace)?.lifetime.abort();
    controllers.delete(workspace);
}

function grabOffset(source, clientY) {
    const rect = source.getBoundingClientRect();
    return Math.min(rect.height, Math.max(0, clientY - rect.top));
}

function clearGuide(workspace, state) {
    const guide = workspace.querySelector("[data-week-drop-guide]");
    if (guide) guide.hidden = true;
    state.preview = null;
}

function reset(workspace, state) {
    clearGuide(workspace, state);
    state.active = null;
    state.pointer = null;
    state.released = null;
}
