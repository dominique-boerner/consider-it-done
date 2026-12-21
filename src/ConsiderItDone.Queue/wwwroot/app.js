// What the pages of the CID server move by themselves, as the page of Meerkat does: the dots behind
// the page, which light up around the pointer (DotGrid), and the frame of a field, whose edge
// carries a light that runs round it while something happens (GlowFrame). Both are kept in step
// with the plugin: the numbers here are the numbers there.
(() => {
    'use strict';

    // ---- The dots ---------------------------------------------------------------------------------
    // The dots themselves are drawn by the stylesheet; here they only learn where the pointer is.
    const away = '-9999px';
    function point(event) {
        for (const dots of document.querySelectorAll('.dots')) {
            const box = dots.getBoundingClientRect();
            const inside = event && event.clientX >= box.left && event.clientX <= box.right && event.clientY >= box.top && event.clientY <= box.bottom;
            dots.style.setProperty('--px', inside ? `${event.clientX - box.left}px` : away);
            dots.style.setProperty('--py', inside ? `${event.clientY - box.top}px` : away);
        }
    }

    document.addEventListener('pointermove', point, { passive: true });
    document.addEventListener('pointerleave', () => point(null));
    window.addEventListener('blur', () => point(null));

    // ---- The frame with the light -------------------------------------------------------------------
    const pace = 900;        // How fast the light runs along the edge, in pixels a second.
    const speedUp = 0.4;     // Seconds from rest to its pace.
    const slowDown = 0.7;    // Seconds from its pace to rest.
    const longestStep = 0.1; // A frame that comes late would make the light leap.
    const violet = [139, 92, 246];
    const teal = [20, 184, 166];
    const frames = new WeakMap();

    const faded = (color, alpha) => `rgba(${color[0]}, ${color[1]}, ${color[2]}, ${Math.min(Math.max(alpha, 0), 1)})`;

    function colorOf(text) {
        const hex = /^#([0-9a-f]{6})$/i.exec(text.trim());
        if (hex) return [0, 2, 4].map(at => parseInt(hex[1].slice(at, at + 2), 16));
        const rgb = /rgba?\(\s*(\d+)[,\s]+(\d+)[,\s]+(\d+)/.exec(text);
        return rgb ? [Number(rgb[1]), Number(rgb[2]), Number(rgb[3])] : violet;
    }

    // The way the light goes: clockwise round the edge from the top left, with corners rounded so
    // wide that it takes them in a curve.
    function track(left, top, width, height) {
        const right = left + width, bottom = top + height;
        const radius = Math.min(width, height) / 2;
        const across = width - 2 * radius, down = height - 2 * radius, corner = Math.PI * radius / 2;
        const length = 2 * (across + down) + 4 * corner;
        const bend = (cx, cy, from, along) => {
            const angle = from + along / radius;
            return { x: cx + Math.cos(angle) * radius, y: cy + Math.sin(angle) * radius, dx: -Math.sin(angle), dy: Math.cos(angle) };
        };
        return {
            length,
            rest: across + corner + down + corner / 2,
            at(distance) {
                let along = ((distance % length) + length) % length;
                if (along < across) return { x: left + radius + along, y: top, dx: 1, dy: 0 };
                along -= across;
                if (along < corner) return bend(right - radius, top + radius, -Math.PI / 2, along);
                along -= corner;
                if (along < down) return { x: right, y: top + radius + along, dx: 0, dy: 1 };
                along -= down;
                if (along < corner) return bend(right - radius, bottom - radius, 0, along);
                along -= corner;
                if (along < across) return { x: right - radius - along, y: bottom, dx: -1, dy: 0 };
                along -= across;
                if (along < corner) return bend(left + radius, bottom - radius, Math.PI / 2, along);
                along -= corner;
                if (along < down) return { x: left, y: bottom - radius - along, dx: 0, dy: -1 };
                along -= down;
                return bend(left + radius, top + radius, Math.PI, Math.min(along, corner));
            },
        };
    }

    // Moves the light on by one frame. While it spins it gets up to its pace; after that it keeps
    // going until it can just slow down into its corner, and stops there. It never runs back.
    function step(motion, spinning, seconds, round) {
        if (!spinning && motion.still) return motion;
        const full = 1 / round, gain = full / speedUp, loss = full / slowDown;
        let { position, speed, rest } = motion;
        rest = spinning ? null : rest ?? Math.ceil(position + full * full / (2 * loss));
        speed = rest !== null && rest - position <= speed * speed / (2 * loss)
            ? Math.sqrt(2 * loss * Math.max(rest - position, 0))
            : Math.min(full, speed + gain * seconds);
        position += speed * seconds;
        return rest !== null && rest - position < 1e-4 ? { position: 0, speed: 0, rest: null, still: true } : { position, speed, rest, still: false };
    }

    function draw(canvas, state, width, height, ratio) {
        const frame = canvas.parentElement;
        const style = getComputedStyle(frame);
        const radius = parseFloat(style.borderTopLeftRadius) || 16;
        const accent = colorOf(style.getPropertyValue('--accent'));
        const strength = state.strength;

        if (canvas.width !== Math.round(width * ratio) || canvas.height !== Math.round(height * ratio)) {
            canvas.width = Math.round(width * ratio);
            canvas.height = Math.round(height * ratio);
        }

        const context = canvas.getContext('2d');
        context.setTransform(ratio, 0, 0, ratio, 0, 0);
        context.clearRect(0, 0, width, height);

        const [left, top, w, h] = [0.5, 0.5, width - 1, height - 1];
        const way = track(left, top, w, h);
        const light = way.at(way.rest + (state.motion.position % 1) * way.length);
        const reach = Math.max(h, 0.3 * w);
        const shape = target => {
            target.beginPath();
            target.roundRect(left, top, w, h, Math.min(radius, w / 2, h / 2));
        };

        // The glow inside spreads from the light, wider than high, and is cut off at the frame.
        context.save();
        shape(context);
        context.clip();
        context.translate(light.x, light.y);
        context.scale(0.6 * w, 1.4 * h);
        const glow = context.createRadialGradient(0, 0, 0, 0, 0, 1);
        glow.addColorStop(0, faded(violet, 0.16 * strength));
        glow.addColorStop(0.45, faded(accent, 0.06 * strength));
        glow.addColorStop(1, faded(accent, 0));
        context.fillStyle = glow;
        context.fillRect(-4, -4, 8, 8);
        context.restore();

        // Along the edge the light turns from violet behind it to teal ahead of it, and fades with
        // the distance from it. The colours lie along the way it goes, so they swing round a corner with it.
        const edge = state.edge ??= document.createElement('canvas');
        if (edge.width !== canvas.width || edge.height !== canvas.height) {
            edge.width = canvas.width;
            edge.height = canvas.height;
        }

        const pen = edge.getContext('2d');
        pen.setTransform(ratio, 0, 0, ratio, 0, 0);
        pen.globalCompositeOperation = 'source-over';
        pen.clearRect(0, 0, width, height);
        const colours = pen.createLinearGradient(
            light.x - light.dx * 0.6 * reach, light.y - light.dy * 0.6 * reach,
            light.x + light.dx * 0.6 * reach, light.y + light.dy * 0.6 * reach);
        colours.addColorStop(0, faded(violet, 1));
        colours.addColorStop(0.5, faded(accent, 1));
        colours.addColorStop(1, faded(teal, 1));
        pen.strokeStyle = colours;
        pen.lineWidth = 1.5;
        shape(pen);
        pen.stroke();
        pen.globalCompositeOperation = 'destination-in';
        const fade = pen.createRadialGradient(light.x, light.y, 0, light.x, light.y, reach);
        fade.addColorStop(0, faded([0, 0, 0], strength));
        fade.addColorStop(0.5, faded([0, 0, 0], 0.7 * strength));
        fade.addColorStop(1, faded([0, 0, 0], 0));
        pen.fillStyle = fade;
        pen.fillRect(0, 0, width, height);

        context.setTransform(1, 0, 0, 1, 0, 0);
        context.drawImage(edge, 0, 0);
    }

    let before = null;
    function frame(now) {
        const seconds = before === null ? 0 : Math.min(Math.max((now - before) / 1000, 0), longestStep);
        before = now;
        for (const canvas of document.querySelectorAll('canvas.glow-light')) {
            const holder = canvas.parentElement;
            if (!holder) continue;
            let state = frames.get(canvas);
            if (!state) frames.set(canvas, state = { motion: { position: 0, speed: 0, rest: null, still: true }, strength: 0.7, drawn: '' });

            const width = holder.clientWidth, height = holder.clientHeight;
            if (width <= 2 || height <= 2) continue;
            const spinning = holder.dataset.spin === 'true';
            const aim = spinning ? 1 : holder.matches(':focus-within') ? 0.9 : 0.7;

            // The light fades from one strength to the next rather than jumping: a quarter of a second, easing out.
            state.strength += (aim - state.strength) * Math.min(1, seconds / 0.08);
            if (Math.abs(aim - state.strength) < 0.002) state.strength = aim;
            const way = track(0.5, 0.5, width - 1, height - 1);
            state.motion = step(state.motion, spinning, seconds, Math.max(way.length, 1) / pace);

            const ratio = window.devicePixelRatio || 1;
            const key = `${width}x${height}@${ratio}:${state.motion.position.toFixed(4)}:${state.strength.toFixed(3)}:${document.documentElement.dataset.look ?? ''}`;
            if (key === state.drawn) continue;
            state.drawn = key;
            draw(canvas, state, width, height, ratio);
        }

        requestAnimationFrame(frame);
    }

    requestAnimationFrame(frame);

    // ---- The focus, given back ---------------------------------------------------------------------
    // A panel that closed gives the focus back to the button that opened it. The server asks for
    // that a moment after the panel is gone: where its user is in a field by then, they stay there.
    window.cid = {
        // The greeting of the start page by the hour of the day where the browser is.
        greet(element) {
            if (!element) return;
            const hour = new Date().getHours();
            element.textContent = hour < 12 ? 'Good morning' : hour < 18 ? 'Good afternoon' : 'Good evening';
        },
        // Where the browser shows the files last chosen in a file field from, for their small pictures, in the order of the files.
        previews(id) {
            const field = document.getElementById(id);
            return field && field.cidPreviews ? field.cidPreviews : [];
        },
        // The page has read what was chosen: the field is emptied, so that the same file can be chosen again.
        chosen(id) {
            const field = document.getElementById(id);
            if (field) field.value = '';
        },
        // The title of the tab, which carries the number of runs that need their user.
        title(text) {
            if (typeof text === 'string' && document.title !== text) document.title = text;
        },
        // Notifications of the browser for a run that came to need its user: wanted by this browser
        // alone, under one key, and shown only with its permission and while nobody looks at the page.
        // What a run changed, beside its conversation: whether it shows and how wide it is are kept in the browser.
        changes: {
            wide: () => window.matchMedia('(min-width: 1200px)').matches,
            // Where the page is wide they show unless they were folded away; where it is narrow the conversation shows first.
            shown() {
                if (!this.wide()) return false;
                try { return localStorage.getItem('cid.changes') !== 'off'; } catch { return true; }
            },
            // "on" or "off", as the page of a run asks.
            state() { return this.shown() ? 'on' : 'off'; },
            // Only the choice for the wide page is kept: on a narrow one the button switches between the two.
            keep(shown) {
                if (!this.wide()) return;
                try { if (shown) localStorage.removeItem('cid.changes'); else localStorage.setItem('cid.changes', 'off'); } catch { /* A browser that keeps nothing. */ }
            },
            width(px) {
                const most = Math.round(window.innerWidth * 0.72);
                const width = Math.max(320, Math.min(most, Math.round(px)));
                document.documentElement.style.setProperty('--changes', width + 'px');
                try { localStorage.setItem('cid.changes.width', String(width)); } catch { /* A browser that keeps nothing. */ }
                return width;
            },
        },
        notify: (() => {
            const key = 'cid.notify';
            const there = () => 'Notification' in window;
            const on = () => { try { return localStorage.getItem(key) === 'on'; } catch { return false; } };
            const keep = wanted => { try { if (wanted) localStorage.setItem(key, 'on'); else localStorage.removeItem(key); } catch { /* A browser that keeps nothing. */ } };
            // 'none' without notifications, 'blocked' where the browser refuses them for this site, else 'on' or 'off'.
            const state = () => !there() ? 'none' : Notification.permission === 'denied' ? 'blocked' : on() && Notification.permission === 'granted' ? 'on' : 'off';
            return {
                state,
                wanted: () => state() === 'on',
                // Asked for on the press of the switch, never by itself.
                async ask() {
                    if (!there()) return 'none';
                    let allowed = Notification.permission;
                    if (allowed === 'default') {
                        try { allowed = await Notification.requestPermission(); } catch { allowed = 'default'; }
                    }
                    keep(allowed === 'granted');
                    return allowed === 'granted' ? 'on' : allowed === 'denied' ? 'blocked' : 'off';
                },
                off() {
                    keep(false);
                },
                // Whether nobody looks at the page: only then a notification says something the page does not.
                away: () => !(document.visibilityState === 'visible' && document.hasFocus()),
                // One per run: its id is its tag, so that two tabs of the pages give one notification.
                tell(id, title, text, address) {
                    if (state() !== 'on') return;
                    try {
                        const note = new Notification(title, { body: text, tag: id });
                        note.onclick = () => {
                            window.focus();
                            note.close();
                            window.location.assign(address);
                        };
                    } catch { /* A browser that shows them only from a service worker: nothing is shown. */ }
                },
            };
        })(),
        // The popover of a choice: below its button, or above where there is no room below, and inside
        // the edges of the window. It is placed against the window, as the frame it stands in cuts
        // off what reaches past it.
        placeChoice(button, pop, end) {
            if (!button || !pop) return;
            const place = () => {
                if (!pop.isConnected || !button.isConnected) return;
                const edge = 8, gap = 6;
                const from = button.getBoundingClientRect();
                pop.style.position = 'fixed';
                pop.style.right = 'auto';
                const width = pop.offsetWidth, height = pop.offsetHeight;
                const left = Math.max(edge, Math.min(end ? from.right - width : from.left, window.innerWidth - edge - width));
                const below = from.bottom + gap + height <= window.innerHeight - edge || from.top - gap - height < edge;
                pop.style.left = `${left}px`;
                pop.style.top = `${below ? from.bottom + gap : from.top - gap - height}px`;
            };
            pop.cidPlace = place;
            place();
            const marked = pop.querySelector('li.marked');
            if (marked) marked.scrollIntoView({ block: 'nearest' });
        },
        // The look of the pages: System, Light or Dark, kept by this browser alone (theme.js).
        theme() {
            return window.cidTheme ? window.cidTheme.get() : 'system';
        },
        setTheme(value) {
            if (window.cidTheme) window.cidTheme.set(value);
        },
        // Which groups of the list of runs are folded, kept by this browser alone.
        groups() {
            try { return localStorage.getItem('cid.groups') || ''; } catch { return ''; }
        },
        keepGroups(names) {
            try { localStorage.setItem('cid.groups', names || ''); } catch { /* A browser that keeps nothing: folded until the page is left. */ }
        },
        focusBack(button) {
            const at = document.activeElement;
            const lost = !at || at === document.body || !at.isConnected || at.closest('#side') !== null;
            if (button && lost) button.focus();
        },
    };

    // Images for a text field: chosen with its paperclip, pasted into it or dropped onto it. All three
    // go through the file field its frame names, so that the page gets them in one way. What is an
    // image is decided by the server; here only the small pictures are made.
    const pictures = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'];
    const hand = (frame, files, pasted) => {
        const field = frame && document.getElementById(frame.dataset.images);
        if (!(field instanceof HTMLInputElement) || files.length === 0) return false;
        const given = new DataTransfer();
        for (const file of files) {
            // An image from the clipboard has no name of its own: the server numbers it.
            const nameless = pasted && (!file.name || /^image\.\w+$/i.test(file.name));
            given.items.add(nameless ? new File([file], `pasted.${(file.type.split('/')[1] || 'png').replace('jpeg', 'jpg')}`, { type: file.type }) : file);
        }
        field.files = given.files;
        field.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    };
    document.addEventListener('change', event => {
        const field = event.target;
        if (!(field instanceof HTMLInputElement) || field.type !== 'file' || !field.id || !document.querySelector(`[data-images="${CSS.escape(field.id)}"]`)) return;
        field.cidPreviews = [...field.files].map(file => pictures.includes(file.type) ? URL.createObjectURL(file) : null);
    }, true);
    document.addEventListener('paste', event => {
        const frame = event.target instanceof Element ? event.target.closest('[data-images]') : null;
        const files = [...(event.clipboardData ? event.clipboardData.files : [])];
        if (frame && files.length > 0 && hand(frame, files, true)) event.preventDefault();
    });
    document.addEventListener('dragover', event => {
        const frame = event.target instanceof Element ? event.target.closest('[data-images]') : null;
        if (frame && event.dataTransfer && [...event.dataTransfer.types].includes('Files')) event.preventDefault();
    });
    document.addEventListener('drop', event => {
        const frame = event.target instanceof Element ? event.target.closest('[data-images]') : null;
        const files = [...(event.dataTransfer ? event.dataTransfer.files : [])];
        if (!frame || files.length === 0) return;
        event.preventDefault();
        hand(frame, files, false);
    });

    // An open popover of a choice stays at its button while the page scrolls or the window changes.
    const replace = () => { for (const pop of document.querySelectorAll('.choice .pop')) if (pop.cidPlace) pop.cidPlace(); };
    window.addEventListener('resize', replace);
    document.addEventListener('scroll', event => { if (!(event.target instanceof Element && event.target.closest('.choice .pop'))) replace(); }, { capture: true, passive: true });
    // The arrows move through the rows of a choice and do not scroll the page behind it.
    document.addEventListener('keydown', event => {
        if (!(event.target instanceof Element) || !event.target.closest('.choice')) return;
        const moves = ['ArrowDown', 'ArrowUp'].includes(event.key) || (['Home', 'End', ' '].includes(event.key) && event.target.tagName !== 'INPUT' && event.target.closest('.choice.open'));
        if (moves && event.key !== ' ') event.preventDefault();
    });

    // A page that came by a link within the pages is written into the one that stands: what the
    // server sent knows nothing of the look chosen, so it is written to the page again.
    document.addEventListener('DOMContentLoaded', () => {
        if (window.Blazor && window.Blazor.addEventListener && window.cidTheme) window.Blazor.addEventListener('enhancedload', window.cidTheme.apply);
    });

    // ---- Times of day -----------------------------------------------------------------------------
    // The server writes a time in its own time of day; whoever reads gets it in theirs.
    const two = number => String(number).padStart(2, '0');
    function localise(root) {
        for (const time of root.querySelectorAll('time[datetime]')) {
            const when = new Date(time.getAttribute('datetime'));
            const text = Number.isNaN(when.getTime()) ? null : `${two(when.getHours())}:${two(when.getMinutes())}`;
            // The text node stays the one the page was drawn with: only what it says changes.
            if (text && time.firstChild && time.firstChild.nodeValue !== text) time.firstChild.nodeValue = text;
        }
    }

    // What is said last is in view while its reader is at the end of the conversation.
    let atEnd = true;
    document.addEventListener('scroll', event => {
        const box = event.target;
        if (box instanceof HTMLElement && box.id === 'scroll') atEnd = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
    }, { capture: true, passive: true });

    let shown = null;
    new MutationObserver(() => {
        localise(document);
        const box = document.getElementById('scroll');
        if (!box) { shown = null; return; }
        if (shown !== location.pathname) { shown = location.pathname; atEnd = true; }
        if (atEnd) box.scrollTop = box.scrollHeight;
    }).observe(document.documentElement, { childList: true, subtree: true, characterData: true });

    // A field grows with what is typed into it, up to what its stylesheet allows.
    document.addEventListener('input', event => {
        const field = event.target;
        if (!(field instanceof HTMLTextAreaElement) || !field.classList.contains('grows')) return;
        field.style.height = 'auto';
        field.style.height = `${field.scrollHeight}px`;
    });
})();

// The line between the conversation of a run and its changes: dragged, or moved with the arrow keys.
(() => {
    'use strict';
    try {
        const kept = parseInt(localStorage.getItem('cid.changes.width') || '', 10);
        if (kept >= 320) document.documentElement.style.setProperty('--changes', kept + 'px');
    } catch { /* A browser that keeps nothing. */ }
    let from = null;
    document.addEventListener('pointerdown', event => {
        const split = event.target.closest && event.target.closest('#changes-split');
        if (!split) return;
        from = split.parentElement;
        document.documentElement.classList.add('dragging');
        event.preventDefault();
    });
    document.addEventListener('pointermove', event => {
        if (from) window.cid.changes.width(from.getBoundingClientRect().right - event.clientX);
    });
    const end = () => { from = null; document.documentElement.classList.remove('dragging'); };
    document.addEventListener('pointerup', end);
    document.addEventListener('pointercancel', end);
    document.addEventListener('keydown', event => {
        if (!event.target || event.target.id !== 'changes-split' || (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight')) return;
        event.preventDefault();
        window.cid.changes.width(event.target.parentElement.getBoundingClientRect().width + (event.key === 'ArrowLeft' ? 32 : -32));
    });
})();
