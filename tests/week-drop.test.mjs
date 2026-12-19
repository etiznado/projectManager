import assert from "node:assert/strict";
import test from "node:test";
import { attachWeekDrag, cancelWeekDrag, consumeWeekDrop, detachWeekDrag }
    from "../src/RaceIT.ProjectManager/wwwroot/weekDrop.js";

function createGesture({ prepared = false, sourceHeight = 192, sameDay = false } = {}) {
    const handlers = new Map();
    const chart = { getBoundingClientRect: () => ({ top: 100, left: 20 }) };
    const guide = { parentElement: chart, hidden: true, style: {} };
    const createElement = (dataset, rect) => ({
        dataset, isConnected: true,
        getBoundingClientRect: () => rect,
        contains(other) { return other === this; },
        closest(selector) {
            return (this.dataset.weekDrag && selector.includes("data-week-drag")) ||
                (this.dataset.date && selector.includes("data-date")) ? this : null;
        }
    });
    const source = createElement({ weekDrag: "source:1", weekPrepared: String(prepared) }, { top: 20, height: sourceHeight });
    const tuesday = createElement({ date: "2026-12-15", pixelsPerHour: "96" }, { top: 100, bottom: 1000, left: 20, right: 120, width: 100 });
    const thursday = createElement({ date: "2026-12-17", pixelsPerHour: "96" }, { top: 100, bottom: 1000, left: 120, right: 220, width: 100 });
    if (sameDay) source.dataset.weekSameDay = tuesday.dataset.date;
    const workspace = {
        dataset: { weekVersion: "1" }, isConnected: true,
        contains: element => [source, tuesday, thursday].includes(element),
        querySelector: () => guide,
        addEventListener: (type, handler, { signal }) => handlers.set(type, { handler, signal })
    };
    function dispatch(type, target, properties = {}) {
        const event = { target, button: 0, prevented: false, preventDefault() { this.prevented = true; }, ...properties };
        const listener = handlers.get(type);
        if (!listener?.signal.aborted) listener?.handler(event);
        return event;
    }
    attachWeekDrag(workspace);
    const pointerY = 20 + sourceHeight / 2;
    dispatch("pointerdown", source, { clientY: pointerY });
    // Native dragstart can be a few pixels away from pointerdown.
    dispatch("dragstart", source, { clientY: pointerY + 10 });
    return { workspace, guide, tuesday, thursday, source, dispatch, grabOffset: sourceHeight / 2 };
}

test("an absence can move to a later quarter within its day, never to another column", () => {
    const { workspace, guide, tuesday, thursday, dispatch, grabOffset } = createGesture({ sameDay: true, sourceHeight: 384 });
    const y = 100 + grabOffset + 384;
    assert.equal(dispatch("dragover", tuesday, { clientX: 60, clientY: y }).prevented, true);
    assert.equal(guide.style.top, "384px");
    assert.equal(dispatch("dragover", thursday, { clientX: 150, clientY: y }).prevented, false);
    assert.equal(guide.hidden, true);
    dispatch("drop", thursday, { clientX: 150, clientY: y });
    assert.equal(consumeWeekDrop(workspace, "source:1", thursday.dataset.date, "1", 150, y), null);
    detachWeekDrag(workspace);

    const vertical = createGesture({ sameDay: true, sourceHeight: 384 });
    vertical.dispatch("dragover", vertical.tuesday, { clientX: 60, clientY: y });
    vertical.dispatch("drop", vertical.tuesday, { clientX: 60, clientY: y });
    assert.deepEqual(consumeWeekDrop(vertical.workspace, "source:1", vertical.tuesday.dataset.date, "1", 60, y), { minutes: 240 });
    detachWeekDrag(vertical.workspace);
});

test("the same top-edge preview and stored quarter use either the pool card or planned bar offset", () => {
    for (const sourceHeight of [40, 192]) {
        const { workspace, guide, tuesday, source, dispatch, grabOffset } = createGesture({ sourceHeight });
        const y = 100 + grabOffset + 192;
        assert.equal(dispatch("dragover", tuesday, { clientX: 60, clientY: y }).prevented, true);
        assert.equal(guide.hidden, false);
        assert.equal(guide.style.top, "192px");
        dispatch("drop", tuesday, { clientX: 60, clientY: y + 16 });
        dispatch("dragend", source);
        assert.equal(guide.hidden, true);
        // The final pointer moved past the next rounding threshold without a new preview.
        assert.deepEqual(consumeWeekDrop(workspace, "source:1", tuesday.dataset.date, "1", 60, y + 16), { minutes: 120 });
        assert.equal(consumeWeekDrop(workspace, "source:1", tuesday.dataset.date, "1", 60, y + 16), null);
        detachWeekDrag(workspace);
    }
});

test("quarter-hour ties round later and the guide is clamped to zero, independent of day capacity", () => {
    const { workspace, guide, thursday, dispatch, grabOffset } = createGesture({ sourceHeight: 40 });
    dispatch("dragover", thursday, { clientX: 150, clientY: 110 });
    assert.equal(guide.style.top, "0px");
    const y = 100 + grabOffset + 96 * 8.125;
    dispatch("dragover", thursday, { clientX: 150, clientY: y });
    assert.equal(guide.style.left, "100px");
    assert.equal(guide.style.top, "792px");
    dispatch("drop", thursday, { clientX: 150, clientY: y });
    assert.deepEqual(consumeWeekDrop(workspace, "source:1", thursday.dataset.date, "1", 150, y), { minutes: 495 });
    detachWeekDrag(workspace);
});

test("wrong lane, context change and cancel cannot reuse a preview", () => {
    for (const reason of ["different lane", "context", "cancel"]) {
        const { workspace, guide, tuesday, thursday, dispatch } = createGesture();
        dispatch("dragover", tuesday, { clientX: 60, clientY: 240 });
        if (reason === "context") workspace.dataset.weekVersion = "2";
        if (reason === "cancel") cancelWeekDrag(workspace);
        const lane = reason === "different lane" ? thursday : tuesday;
        dispatch("drop", lane, { clientX: 60, clientY: 240 });
        assert.equal(guide.hidden, true);
        assert.equal(consumeWeekDrop(workspace, "source:1", lane.dataset.date, workspace.dataset.weekVersion, 60, 240), null);
        detachWeekDrag(workspace);
    }
});

test("a release outside the lane or after its scale changes cannot commit the previous guide", () => {
    for (const reason of ["outside", "rescaled"]) {
        const { workspace, guide, tuesday, source, dispatch } = createGesture();
        dispatch("dragover", tuesday, { clientX: 60, clientY: 300 });
        assert.equal(guide.hidden, false);
        if (reason === "rescaled") tuesday.dataset.pixelsPerHour = "72";
        const x = reason === "outside" ? 130 : 60;
        dispatch("drop", tuesday, { clientX: x, clientY: 300 });
        dispatch("dragend", source);
        assert.equal(guide.hidden, true);
        assert.equal(consumeWeekDrop(workspace, "source:1", tuesday.dataset.date, "1", x, 300), null);
        detachWeekDrag(workspace);
    }
});

test("prepared cards can be released on a lane without suggesting a position", () => {
    const { workspace, guide, tuesday, dispatch } = createGesture({ prepared: true });
    assert.equal(dispatch("dragover", tuesday, { clientX: 60, clientY: 300 }).prevented, true);
    assert.equal(guide.hidden, true);
    dispatch("drop", tuesday, { clientX: 60, clientY: 300 });
    assert.deepEqual(consumeWeekDrop(workspace, "source:1", tuesday.dataset.date, "1", 60, 300), { minutes: null });
    detachWeekDrag(workspace);
});
