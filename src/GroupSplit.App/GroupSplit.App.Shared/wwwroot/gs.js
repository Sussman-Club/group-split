// Group Split shell helpers. Deliberately small: the design system is
// CSS-first, and this only covers what CSS cannot do on its own.
(function () {
    const storageKey = "groupsplit.theme";
    const root = document.documentElement;
    const supportedLanguages = ["en", "es", "pt"];
    function resolveLanguage(value) {
        const neutral = (value || "").split(/[-_]/)[0].toLowerCase();
        return supportedLanguages.includes(neutral) ? neutral : "en";
    }
    const language = {
        read() {
            const cookie = document.cookie.split("; ").find(c => c.startsWith(".AspNetCore.Culture="));
            try {
                const match = cookie && decodeURIComponent(cookie.substring(cookie.indexOf("=") + 1)).match(/(?:^|\|)uic=([^|]+)/);
                return resolveLanguage(match ? match[1] : navigator.language);
            } catch {
                // A malformed old cookie must not prevent WASM from starting.
                return resolveLanguage(navigator.language);
            }
        },
        apply(value) {
            root.lang = resolveLanguage(value);
            this.save(value);
        },
        save(value) {
            const code = resolveLanguage(value);
            document.cookie = ".AspNetCore.Culture=" + encodeURIComponent("c=" + code + "|uic=" + code)
                + ";path=/;max-age=31536000;samesite=lax" + (location.protocol === "https:" ? ";secure" : "");
        }
    };
    const reduced = window.matchMedia("(prefers-reduced-motion: reduce)");
    // Device detection is deliberately independent of viewport size: tablets
    // and narrow desktop windows should not be mistaken for Android phones.
    function stampAndroid() {
        root.toggleAttribute("data-gs-android", /Android/i.test(navigator.userAgent));
    }
    stampAndroid();

    // ------------------------------------------------------------ theme --

    // Stamp the stored theme before Blazor boots so a dark-mode user never
    // sees a cream flash while the circuit or the runtime comes up.
    function resolve(mode) {
        if (mode === "Dark") return true;
        if (mode === "Light") return false;
        return window.matchMedia("(prefers-color-scheme: dark)").matches;
    }

    let stored = null;
    try {
        stored = localStorage.getItem(storageKey);
    } catch {
        // Storage can be blocked; the system preference is a fine answer.
    }

    // What this file has put on <html>, kept so reapply() can put it back.
    // Every write to either attribute goes through stamp() or markReady().
    let theme = resolve(stored) ? "dark" : "light";
    let ready = false;

    function stamp(isDark) {
        theme = isDark ? "dark" : "light";
        root.dataset.theme = theme;
    }

    function markReady() {
        ready = true;
        root.setAttribute("data-gs-ready", "");
    }

    stamp(theme === "dark");

    // --------------------------------------------------------- counters --

    // An element with `data-gs-count` already holds its final, formatted text.
    // The attribute is the animation's target and its identity: the digits
    // inside the text are counted up to it, and if the attribute changes while
    // a run is in flight (a different group was picked) that run stops rather
    // than pasting a stale figure over fresh data.
    //
    // What is remembered per element is that identity, the final text it is
    // counting towards, and the last text this run itself wrote, because a count
    // writes part-way figures into the element and only the last frame writes the
    // real one. Every way out of a run therefore has to land on the final text: a
    // run that stopped part-way used to leave the part-way figure on screen for
    // good -- $0.99 where the data says $1.00 -- and Blazor never corrected it,
    // because as far as Blazor is concerned it already rendered $1.00 there and
    // nothing changed.
    //
    // Which is why the run only ever writes over its own part-way figures. It used
    // to write the text it remembered whatever was there, and the text it
    // remembered could already be stale: the attribute and the text are two edits,
    // and if the attribute arrives first the run reads the *previous* figure as its
    // final one and pastes it back 900ms later, over the figure the app had since
    // rendered. That is the "right numbers for a moment, then the old ones come
    // back" this file was reported for. A text change that is not this run's own is
    // the app rendering a newer figure, and it becomes the one to land on.
    const running = new WeakMap();

    // Writes a figure through the text node that is already there, rather than
    // through `textContent`, which throws that node away and puts a fresh one in
    // its place. Blazor keeps a reference to the node it rendered and writes its
    // next figure straight into that node -- so replacing it means every later
    // render lands on a node no longer in the document, and whatever this file
    // wrote last stays on screen for good. That is a figure from before the last
    // count sitting under a caption describing the new one, with `data-gs-count`
    // beside it already correct: the words moved and the number did not.
    function setText(el, text) {
        const node = el.firstChild;

        if (node !== null && node.nodeType === 3 && node.nextSibling === null) {
            node.data = text;
            return;
        }

        el.textContent = text;
    }

    function countUp(el) {
        const token = el.getAttribute("data-gs-count");
        if (token === null) return;

        const state = running.get(el);

        // Already counted to this figure. Put the final text back only if what is
        // there is this run's own part-way figure; anything else is the app's, and
        // newer than anything remembered here.
        if (state && state.token === token) {
            if (state.wrote !== null && el.textContent === state.wrote) setText(el, state.final);
            return;
        }

        // The text as rendered is the figure of record. Read before the first
        // frame can overwrite it, and kept, so a later frame or the backstop
        // below can put it back without having to work it out again -- and kept
        // up to date by `noteText` if the app renders a newer one mid-count.
        const final = el.textContent;
        const run = { token: token, final: final, wrote: null };
        running.set(el, run);

        const target = Math.abs(parseFloat(token));
        if (!isFinite(target) || target === 0 || reduced.matches) return;

        const match = final.match(/\d[\d.,]*/);
        if (!match) return;

        const head = final.slice(0, match.index);
        const tail = final.slice(match.index + match[0].length);
        const fraction = match[0].match(/[.,](\d+)$/);
        const decimals = fraction && fraction[1].length <= 2 ? fraction[1].length : 0;
        const grouped = /[.,]\d{3}/.test(match[0]);

        // The attribute and the text are two edits for one figure, and they do not
        // have to arrive together. When they disagree, the text on screen belongs to
        // the *previous* figure and the one for this attribute has not been rendered
        // yet -- so counting towards it would mean landing on a figure the app has
        // already replaced, which is the stale total this run must never leave
        // behind. The count is decoration and the figure is the point: this update
        // goes without its animation, and the text the app is about to render stands.
        const shown = Math.abs(parseFloat(match[0].replace(/,/g, "")));
        if (!isFinite(shown) || Math.abs(shown - target) > 0.5 / Math.pow(10, decimals)) return;

        const start = performance.now();
        const duration = 800;

        // Only ever replaces this run's own part-way figure. `run.final` is
        // whatever the app last rendered, which is not necessarily what it had
        // rendered when the run started.
        function land() {
            if (run.wrote === null || el.textContent === run.wrote) setText(el, run.final);
        }

        function settle() {
            if (el.getAttribute("data-gs-count") === token) land();
        }

        function frame(now) {
            // A newer figure has taken the element over. That run holds its own
            // final text and will land on it, so this one just stops.
            if (el.getAttribute("data-gs-count") !== token) return;

            const t = Math.min(1, (now - start) / duration);

            // Done, or detached mid-count. Either way the figure goes back to
            // the one the data gave, so a node Blazor reuses does not come back
            // still showing whatever fraction of it this run had reached.
            if (t >= 1 || !el.isConnected) {
                land();
                return;
            }

            const eased = 1 - Math.pow(1 - t, 4);
            const text = head + (target * eased).toLocaleString(root.lang, {
                minimumFractionDigits: decimals,
                maximumFractionDigits: decimals,
                useGrouping: grouped
            }) + tail;

            setText(el, text);
            run.wrote = text;

            requestAnimationFrame(frame);
        }

        requestAnimationFrame(frame);

        // requestAnimationFrame is not a promise that the last frame ever
        // arrives: a backgrounded tab stops it outright and a phone throttles
        // it, both of which strand the count wherever it had got to. The figure
        // is the point and the count is decoration, so this makes sure the
        // figure lands whether or not the frames do.
        setTimeout(settle, duration + 100);
    }

    function scan(node) {
        if (!(node instanceof Element)) return;
        if (node.hasAttribute("data-gs-count")) countUp(node);
        for (const el of node.querySelectorAll("[data-gs-count]")) countUp(el);
    }

    // The app rendered a figure into an element a count is running on. The two
    // edits behind one figure -- the attribute and the text -- do not have to
    // arrive together, so this is how a run finds out that the text it read at the
    // start has been overtaken. Its own frames come through here too and are the
    // one text to ignore.
    function noteText(node) {
        const el = node instanceof Element ? node : node.parentElement;
        if (el === null || !el.hasAttribute("data-gs-count")) return;

        const run = running.get(el);
        if (run === undefined) return;

        const text = el.textContent;
        if (text !== run.wrote) run.final = text;
    }

    new MutationObserver(function (records) {
        for (const record of records) {
            if (record.type === "attributes") {
                countUp(record.target);
            } else if (record.type === "characterData") {
                noteText(record.target);
            } else {
                for (const node of record.addedNodes) scan(node);
            }
        }
    }).observe(root, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ["data-gs-count"],
        characterData: true
    });

    if (document.body) {
        scan(document.body);
    } else {
        document.addEventListener("DOMContentLoaded", () => scan(document.body));
    }

    // -------------------------------------------------- before the runtime --

    // The page is server-rendered and interactive only once the WebAssembly
    // runtime has downloaded. The two pieces of chrome that need no data,
    // the theme switcher and the sidebar collapse, work from here in the
    // meantime; Blazor picks up whatever state they left when it takes over.
    const railKey = "groupsplit.rail";

    function read(key) {
        try { return localStorage.getItem(key); } catch { return null; }
    }

    function write(key, value) {
        try { localStorage.setItem(key, value); } catch { /* blocked storage */ }
    }

    document.addEventListener("click", function (event) {
        if (root.hasAttribute("data-gs-ready")) return;

        const seg = event.target.closest(".gs-seg-btn[data-mode]");
        if (seg) {
            const mode = seg.dataset.mode;
            write(storageKey, mode);
            stamp(resolve(mode));
            const group = seg.closest(".gs-seg");
            const buttons = [...group.querySelectorAll(".gs-seg-btn")];
            buttons.forEach(b => b.classList.toggle("active", b === seg));
            group.style.setProperty("--gs-seg-i", String(buttons.indexOf(seg)));
            return;
        }

        if (event.target.closest(".gs-sidebar-toggle")) {
            const shell = document.querySelector(".gs-shell");
            if (!shell) return;
            const rail = shell.classList.toggle("is-rail");
            write(railKey, rail ? "1" : "0");
        }
    });

    function applyRail() {
        const shell = document.querySelector(".gs-shell");
        if (shell && read(railKey) === "1") shell.classList.add("is-rail");
    }

    if (document.body) applyRail(); else document.addEventListener("DOMContentLoaded", applyRail);

    window.gs = {
        language,
        scrollToSection(id) {
            const section = document.getElementById(id);
            if (!section) return;

            section.scrollIntoView({
                block: "start",
                behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "instant" : "smooth"
            });
        },

        async downloadPersonalData() {
            try {
                const response = await fetch("/api/users/me/export", {
                    credentials: "same-origin", cache: "no-store", signal: AbortSignal.timeout(9 * 60 * 1000)
                });
                if (response.status === 401 || response.redirected)
                    return "Please sign in again, then retry your download.";
                if (!response.ok || !response.headers.get("content-type")?.startsWith("application/zip"))
                    return "Your records could not be exported. Please retry; if this continues, contact support.";
                const blob = await response.blob();
                const url = URL.createObjectURL(blob);
                const link = document.createElement("a");
                link.href = url;
                link.download = "groupsplit-personal-data.zip";
                document.body.appendChild(link);
                link.click();
                link.remove();
                // Allow the browser to start consuming the object URL before releasing it.
                setTimeout(() => URL.revokeObjectURL(url), 60000);
                return null;
            } catch {
                return "Your records could not be downloaded. Check your connection and retry.";
            }
        },

        setTheme(isDark) {
            stamp(isDark);
        },

        // Called once Blazor has rendered interactively: hands the chrome over
        // and hides the boot indicator.
        ready() {
            markReady();
        },

        // Called by GroupSplit.App.Shared.lib.module.js after every enhanced
        // page update. Enhanced navigation rewrites <html> to match the
        // server's copy of the next page and removes any attribute that copy
        // does not have; the server's <html> has neither of these, so without
        // this a link followed before the runtime takes over dropped the page
        // to the light palette and brought the boot bar back, with rows and
        // chips muted under it.
        reapply() {
            stampAndroid();
            root.lang = language.read();
            if (root.dataset.theme !== theme) root.dataset.theme = theme;
            if (ready && !root.hasAttribute("data-gs-ready")) root.setAttribute("data-gs-ready", "");
        },

        rail() {
            return read(railKey) === "1";
        },

        setRail(value) {
            write(railKey, value ? "1" : "0");
        },

        // The browser's offset from UTC, in minutes, with the sign .NET uses: -240 for
        // Miami in summer, +60 for Madrid in winter. JavaScript's own getTimezoneOffset() is the
        // other way round (minutes *behind* UTC), hence the negation. This is the one
        // source of "where is the person" for every date the app shows or sends.
        tzOffsetMinutes() {
            return -new Date().getTimezoneOffset();
        },

        timeZone() {
            let saved = null;
            try { saved = localStorage.getItem("groupsplit.timeZone"); } catch { /* Device zone remains available. */ }
            try { return saved || Intl.DateTimeFormat().resolvedOptions().timeZone; } catch { return null; }
        },

        timeZones() {
            return typeof Intl.supportedValuesOf === "function"
                ? ["UTC", ...Intl.supportedValuesOf("timeZone")]
                : ["UTC", Intl.DateTimeFormat().resolvedOptions().timeZone].filter(Boolean);
        },

        setTimeZone(value) {
            try {
                if (value) localStorage.setItem("groupsplit.timeZone", value);
                else localStorage.removeItem("groupsplit.timeZone");
            } catch { /* The choice applies for this session when storage is unavailable. */ }
            return value || Intl.DateTimeFormat().resolvedOptions().timeZone;
        },

        timeFormat() {
            try { return localStorage.getItem("groupsplit.timeFormat") || "system"; }
            catch { return "system"; }
        },

        setTimeFormat(value) {
            try {
                if (value === "12" || value === "24") localStorage.setItem("groupsplit.timeFormat", value);
                else localStorage.removeItem("groupsplit.timeFormat");
            } catch { /* The choice applies for this session. */ }
        },

        // Puts text on the clipboard, and says whether it got there. The async
        // API is unavailable outside a secure context and can be refused by
        // permission, so the old selection-and-execCommand route stays as a
        // fallback -- a join link nobody can copy is a join link nobody shares.
        // Answering false rather than throwing lets the caller show the text to
        // be copied by hand instead of an error about the clipboard.
        async copy(text) {
            try {
                if (navigator.clipboard && window.isSecureContext) {
                    await navigator.clipboard.writeText(text);
                    return true;
                }
            } catch {
                // Fall through: refused, or no permission.
            }

            try {
                const el = document.createElement("textarea");
                el.value = text;
                el.setAttribute("readonly", "");
                el.style.position = "fixed";
                el.style.opacity = "0";
                document.body.appendChild(el);
                el.select();

                const copied = document.execCommand("copy");
                document.body.removeChild(el);

                return copied;
            } catch {
                return false;
            }
        },

        // Submits a POST as a full page load, for the one endpoint that has to
        // be both: signing out ends in a redirect to Keycloak, which a fetch
        // cannot follow, and it is a POST so another site cannot sign anybody
        // out with a link. `fields` carries the antiforgery token.
        postForm(action, fields) {
            const form = document.createElement("form");
            form.method = "post";
            form.action = action;
            form.hidden = true;

            for (const [name, value] of Object.entries(fields ?? {})) {
                const input = document.createElement("input");
                input.type = "hidden";
                input.name = name;
                input.value = value;
                form.appendChild(input);
            }

            document.body.appendChild(form);
            form.submit();
        },

        // ------------------------------------------------------- plaid --

        // Plaid Link runs in the browser because it has to: the person's bank
        // credentials are typed into Plaid's own frame and never reach this
        // origin. What comes back is a one-time public token, useless without
        // the server's credentials, which the server exchanges for a lasting one.
        plaid: {
            // Fetched the first time somebody links a bank rather than on every
            // page load, so a person who never links one never pays for it.
            script: null,

            load() {
                if (this.script) return this.script;

                this.script = new Promise((resolve, reject) => {
                    if (window.Plaid) return resolve();

                    const el = document.createElement("script");
                    el.src = "https://cdn.plaid.com/link/v2/stable/link-initialize.js";
                    el.onload = () => resolve();
                    el.onerror = () => reject(new Error("Plaid Link could not be loaded."));
                    document.head.appendChild(el);
                });

                return this.script;
            },

            // Where a link in flight is written down. An OAuth bank takes the
            // whole browser to its own sign-in page, so the page that opened
            // Link is gone by the time the person comes back and the token it
            // was holding went with it. Session storage, so it belongs to this
            // tab and leaves when the tab does.
            key: "gs.plaid.pending",

            remember(token, connectionId) {
                try {
                    sessionStorage.setItem(this.key, JSON.stringify({ token, connectionId }));
                } catch {
                    // Private browsing, or storage switched off. Only the redirect
                    // flow needs this; the popup one finishes on the page it started.
                }
            },

            forget() {
                try {
                    sessionStorage.removeItem(this.key);
                } catch { /* nothing was written */ }
            },

            pending() {
                try {
                    const held = sessionStorage.getItem(this.key);

                    if (!held)
                        return null;

                    // Checked rather than trusted. This is storage a person can
                    // edit, and what it says crosses into .NET as a typed record:
                    // a connectionId that is not a Guid fails to deserialise
                    // there, which reaches the return page as an exception rather
                    // than as the ordinary "nothing to pick up" it should be.
                    const session = JSON.parse(held);
                    const token = session?.token;
                    const connectionId = session?.connectionId ?? null;

                    if (typeof token !== "string" || token.length === 0)
                        return null;

                    if (connectionId !== null && typeof connectionId !== "string")
                        return null;

                    return { token, connectionId };
                } catch {
                    return null;
                }
            },

            // onSuccess and onExit are exclusive and one of them always runs, so
            // the .NET side is always answered and never waits forever. Either
            // way the session is over and what was written down is dropped.
            handlers(callback) {
                return {
                    onSuccess: (publicToken) => {
                        this.forget();
                        callback.invokeMethodAsync("OnSuccess", publicToken);
                    },
                    onExit: (error) => {
                        this.forget();
                        callback.invokeMethodAsync("OnExit", error ? error.error_code : null);
                    }
                };
            },

            async open(token, connectionId, callback) {
                await this.load();

                // Written down before it opens, because for an OAuth institution
                // the next thing that happens is this page being navigated away.
                this.remember(token, connectionId);

                try {
                    window.Plaid.create({ token, ...this.handlers(callback) }).open();
                } catch (e) {
                    // Nothing opened, so neither handler will ever run and neither
                    // will drop what was just written. Left there, it outlives the
                    // session it describes: the return page would find a token no
                    // bank is holding and try to finish a link nobody started.
                    this.forget();
                    throw e;
                }
            },

            // Coming back from the bank's own sign-in page. Link is re-created
            // with the token the session started with and the address it landed
            // on, and picks up where it left off rather than starting again.
            async resume(token, callback) {
                await this.load();

                try {
                    window.Plaid.create({
                        token,
                        receivedRedirectUri: window.location.href,
                        ...this.handlers(callback)
                    }).open();
                } catch (e) {
                    // As above, and it matters more here: this is the only page
                    // that reads what was written down, so an entry it could not
                    // use would meet the same failure on every visit after.
                    this.forget();
                    throw e;
                }
            }
        }
    };
})();
