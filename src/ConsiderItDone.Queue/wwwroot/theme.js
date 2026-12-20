// The look of the pages its user chose on /machine: kept by this browser alone under one key, and
// written to the page before its sheet applies, so that no page shows the other look for a moment.
// This file is loaded in the head and blocks: it must not wait for anything.
(() => {
    'use strict';
    const key = 'cid.theme';
    const chosen = value => value === 'light' || value === 'dark' ? value : 'system';

    function read() {
        try { return chosen(localStorage.getItem(key)); } catch { return 'system'; }
    }

    function apply() {
        const look = read();
        const root = document.documentElement;
        if (look === 'system') root.removeAttribute('data-theme');
        else if (root.getAttribute('data-theme') !== look) root.setAttribute('data-theme', look);
    }

    window.cidTheme = {
        get: read,
        set(value) {
            try {
                if (chosen(value) === 'system') localStorage.removeItem(key);
                else localStorage.setItem(key, chosen(value));
            } catch { /* A browser that keeps nothing: the look holds until the page is left. */ }
            const look = chosen(value);
            if (look === 'system') document.documentElement.removeAttribute('data-theme');
            else document.documentElement.setAttribute('data-theme', look);
        },
        apply,
    };

    apply();
    // Another tab of this browser chose: this one follows.
    window.addEventListener('storage', event => { if (event.key === key || event.key === null) apply(); });
})();
