// Match the canvas to Fluent's saved mode before the Blazor initializer paints its tokens.
(() => {
    const scheme = document.querySelector('meta[name="color-scheme"]');
    try {
        const mode = JSON.parse(localStorage.getItem('fluentui-blazor:theme-settings'))?.mode;
        if (mode === 'light' || mode === 'dark') scheme.content = mode;
    } catch (error) {
        if (!(error instanceof SyntaxError || error instanceof DOMException)) throw error;
        // Storage is optional; the declared light/dark scheme follows the OS.
    }
    document.addEventListener('themeChanged', event => {
        scheme.content = event.detail.isDark ? 'dark' : 'light';
    }, true);
})();
