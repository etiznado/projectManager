export function prepareVersionCopy(panel) {
    if (!panel?.isConnected) return;
    const button = panel.querySelector('button');
    const sha = panel.querySelector('.version-sha').textContent;
    const status = panel.querySelector('[role="status"]');

    // The listener lives only on this dialog's button, which is removed when the dialog closes.
    button.addEventListener('click', async () => {
        status.textContent = '';
        try {
            await navigator.clipboard.writeText(sha);
            status.textContent = 'SHA copiado.';
        } catch {
            status.textContent = 'No se pudo copiar. Selecciona el SHA para copiarlo manualmente.';
        }
    });
    button.disabled = false;
}
