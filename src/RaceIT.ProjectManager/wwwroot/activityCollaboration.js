const dropHandlers = new WeakMap();
const viewerHandlers = new WeakMap();

export function attachDrop(panel) {
    const popup = panel.closest('[role="dialog"]');
    if (!popup) return;

    const containsFiles = (event) => event.dataTransfer?.types.includes("Files");
    const onDragOver = (event) => {
        if (!containsFiles(event)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = "copy";
    };

    const onDrop = (event) => {
        if (!containsFiles(event)) return;
        event.preventDefault();
        event.stopPropagation();

        const input = panel.querySelector("#activity-photo-input");
        if (!input || input.disabled || !event.dataTransfer.files.length) return;
        input.files = event.dataTransfer.files;
        input.dispatchEvent(new Event("change", { bubbles: true }));
    };

    popup.addEventListener("dragover", onDragOver);
    popup.addEventListener("drop", onDrop);
    dropHandlers.set(panel, () => {
        popup.removeEventListener("dragover", onDragOver);
        popup.removeEventListener("drop", onDrop);
    });
}

export function detachDrop(panel) {
    dropHandlers.get(panel)?.();
    dropHandlers.delete(panel);
}

export function showPhoto(dialog) {
    if (!dialog?.isConnected || dialog.closest("[hidden]")) return false;
    if (dialog.open) return true;

    const dismiss = () => dialog.querySelector(".modal-close")?.click();
    const onCancel = (event) => {
        event.preventDefault();
        dismiss();
    };
    const onClick = (event) => {
        if (event.target !== dialog) return;
        const rect = dialog.getBoundingClientRect();
        if (event.clientX < rect.left || event.clientX > rect.right ||
            event.clientY < rect.top || event.clientY > rect.bottom) dismiss();
    };
    let swipe = null;
    const onPointerDown = (event) => {
        if (event.pointerType !== "touch") return;
        swipe = event.isPrimary && event.target.matches(".activity-viewer-image")
            ? { id: event.pointerId, x: event.clientX, y: event.clientY }
            : null;
    };
    const onPointerUp = (event) => {
        if (swipe?.id !== event.pointerId) return;
        const deltaX = event.clientX - swipe.x;
        const deltaY = event.clientY - swipe.y;
        swipe = null;
        if (Math.abs(deltaX) < 48 || Math.abs(deltaX) < 1.3 * Math.abs(deltaY)) return;

        const direction = deltaX < 0 ? "next" : "previous";
        const button = dialog.querySelector(`[data-photo-nav="${direction}"]`);
        if (button?.getAttribute("aria-disabled") === "false") button.click();
    };
    const cancelSwipe = (event) => {
        if (swipe?.id === event.pointerId) swipe = null;
    };

    dialog.showModal();
    const controller = new AbortController();
    const options = { signal: controller.signal };
    dialog.addEventListener("cancel", onCancel, options);
    dialog.addEventListener("click", onClick, options);
    dialog.addEventListener("pointerdown", onPointerDown, options);
    dialog.addEventListener("pointerup", onPointerUp, options);
    dialog.addEventListener("pointercancel", cancelSwipe, options);
    dialog.addEventListener("lostpointercapture", cancelSwipe, options);
    viewerHandlers.set(dialog, controller);
    return true;
}

export function detachViewer(dialog) {
    viewerHandlers.get(dialog)?.abort();
    viewerHandlers.delete(dialog);
}

export function closePhoto(dialog, sourceId) {
    detachViewer(dialog);
    dialog?.close();
    document.getElementById(sourceId)?.focus();
}
export function highlightComment(id) {
    const comment = document.getElementById(id);
    if (!comment) return;
    requestAnimationFrame(() => {
        comment.focus({ preventScroll: true });
        comment.scrollIntoView({ block: "nearest", inline: "nearest" });
    });
}
