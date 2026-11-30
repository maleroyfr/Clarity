// Blazor replaces the prerendered shell when the circuit starts. A drawer opened or
// navigation collapsed before then is carried to the interactive shell in the same batch.
let carried = null;

// In 5.1 the hamburger tracks desktop *collapse* on its wrapper. Expose actual
// expansion on the focusable button; leave activation and drawer behavior to Fluent.
customElements.define('clarity-navigation', class extends HTMLElement {
    connectedCallback() {
        queueMicrotask(() => {
            if (!this.isConnected) return;
            const layout = this.layout = this.closest('#app-layout');
            const toggle = this.toggle = this.querySelector('#navigation-toggle');
            const button = toggle.querySelector('fluent-button');
            const sync = () => {
                const mobile = layout.hasAttribute('mobile');
                const expanded = toggle.getAttribute('aria-expanded') === 'true';
                button.setAttribute('aria-controls', mobile ? 'navigation-toggle-drawer' : 'workspace-navigation');
                button.setAttribute('aria-expanded', String(mobile ? expanded : !expanded));
            };
            const breakpoint = () => {
                const collapsed = !layout.hasAttribute('mobile') && document.getElementById('workspace-navigation')?.hidden;
                toggle.setAttribute('aria-expanded', String(!!collapsed));
                sync();
            };
            this.stateObserver = new MutationObserver(sync);
            this.stateObserver.observe(toggle, { attributes: true, attributeFilter: ['aria-expanded'] });
            this.sizeObserver = new MutationObserver(breakpoint);
            this.sizeObserver.observe(layout, { attributes: true, attributeFilter: ['mobile'] });
            sync();
            const replay = carried;
            carried = null;
            if (replay) this.replay(replay.mobile, 300);
        });
    }

    // Wait until Fluent has initialized the new toggle and measured the same breakpoint.
    replay(mobile, frames) {
        const { layout, toggle } = this;
        if (!this.isConnected || toggle.getAttribute('aria-expanded') === 'true') return;
        if (toggle.fluentHamburgerInitialized && layout.fluentLayoutInitialized && layout.hasAttribute('mobile') === mobile) toggle.click();
        else if (frames > 0) requestAnimationFrame(() => this.replay(mobile, frames - 1));
    }

    disconnectedCallback() {
        this.stateObserver?.disconnect();
        this.sizeObserver?.disconnect();
        if (this.toggle?.getAttribute('aria-expanded') === 'true') {
            carried = { mobile: this.layout.hasAttribute('mobile') };
            setTimeout(() => carried = null);
        }
    }
});

// Fluent handles Escape. Restore focus when the dismissed popover contained it,
// unless the key belongs to a nested open selector.
document.addEventListener('keydown', event => {
    const profile = event.target.closest?.('#account-menu-popover');
    if (event.key === 'Escape' && profile && !profile.querySelector('[aria-expanded="true"]')) {
        document.getElementById('account-menu-trigger')?.focus({ preventScroll: true });
    }
}, true);
