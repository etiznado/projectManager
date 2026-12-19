export function containsPoint(element, x, y) {
    if (!element?.isConnected) return false;
    const rect = element.getBoundingClientRect();
    return x >= rect.left && x < rect.right && y >= rect.top && y < rect.bottom;
}

export function elapsedMinuteAt(element, clientY, pixelsPerHour) {
    if (!element?.isConnected || !(pixelsPerHour > 0)) return null;
    const rect = element.getBoundingClientRect();
    if (clientY < rect.top || clientY > rect.bottom) return null;
    return Math.round((clientY - rect.top) * 60 / pixelsPerHour);
}
