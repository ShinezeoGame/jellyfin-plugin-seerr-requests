/* Shinflix Requests — bouton « Demandes » et fenêtre de recherche dans le client web Jellyfin. */
(function () {
    'use strict';

    if (window.__seerrRequestsLoaded) return;
    window.__seerrRequestsLoaded = true;

    var POSTER = 'https://image.tmdb.org/t/p/w342';
    var THUMB = 'https://image.tmdb.org/t/p/w154';
    var LABELS = {
        available: 'Disponible',
        partial: 'Partiel',
        processing: 'En cours',
        approved: 'Validée',
        pending: 'En attente',
        blocked: 'Bloqué',
        declined: 'Refusée',
        failed: 'Échec'
    };
    var ICON_REQUEST = '<svg viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M4 6H2v14c0 1.1.9 2 2 2h14v-2H4V6zm16-4H8c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm-1 9h-4v4h-2v-4H9V9h4V5h2v4h4v2z"/></svg>';
    var ICON_CLOSE = '<svg viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z"/></svg>';

    var me = null;
    var meUser = null;
    var meLoading = false;
    var ui = null;
    var lastFocus = null;
    var mineToken = 0;
    var search = { query: '', page: 0, totalPages: 0, items: [], token: 0, timer: 0 };

    // ---------- API ----------

    function client() {
        var c = window.ApiClient;
        return c && typeof c.accessToken === 'function' && c.accessToken() ? c : null;
    }

    function call(method, path, body) {
        var c = client();
        if (!c) return Promise.reject(new Error('Non connecté'));
        var request = { type: method, url: c.getUrl('Seerr/' + path), dataType: 'json' };
        if (body) {
            request.data = JSON.stringify(body);
            request.contentType = 'application/json';
        }
        return c.ajax(request).catch(function (response) {
            if (response && typeof response.json === 'function') {
                return response.json().then(function (data) {
                    throw new Error((data && data.message) || 'Erreur');
                }, function () {
                    throw new Error('Erreur');
                });
            }
            throw new Error('Seerr injoignable');
        });
    }

    function loadMe() {
        var c = client();
        if (!c || meLoading) return;
        meLoading = true;
        var userId = c.getCurrentUserId();
        call('GET', 'Me').then(function (data) {
            me = data;
        }, function () {
            me = { configured: true, linked: true, error: true };
        }).then(function () {
            meUser = userId;
            meLoading = false;
            schedule();
            if (ui && !ui.root.hidden) {
                renderRights();
                if (ui.viewSearch.hidden && ui.viewMine.hidden) showView('search');
            }
        });
    }

    // ---------- Utilitaires ----------

    function el(tag, className, text) {
        var node = document.createElement(tag);
        if (className) node.className = className;
        if (text != null) node.textContent = text;
        return node;
    }

    function typeLabel(item) {
        return item.type === 'tv' ? 'Série' : 'Film';
    }

    function rights(type) {
        return (me && me[type]) || { canRequest: false, autoApprove: false };
    }

    function openInJellyfin(jellyfinId) {
        var c = client();
        closeOverlay();
        window.location.hash = '#/details?id=' + encodeURIComponent(jellyfinId) + (c ? '&serverId=' + encodeURIComponent(c.serverId()) : '');
    }

    // ---------- Thème ----------

    // Lit les couleurs, arrondis et flous du thème actif (variables de Jellyfin 12, et celles d'Abyss si présent).
    function themeTokens() {
        var rootStyle = getComputedStyle(document.documentElement);
        var bodyStyle = getComputedStyle(document.body);
        var probe = el('span');
        probe.style.cssText = 'position:absolute;visibility:hidden;pointer-events:none;font-size:16px';
        document.body.appendChild(probe);

        function v(name) {
            return rootStyle.getPropertyValue(name).trim();
        }

        function color(value) {
            probe.style.color = '';
            if (value) probe.style.color = /^\d/.test(value) ? 'rgb(' + value + ')' : value;
            return probe.style.color ? getComputedStyle(probe).color : '';
        }

        function rgb(value, fallback) {
            var m = (color(value) || '').match(/[\d.]+/g);
            return m && m.length >= 3 ? m.slice(0, 3).map(function (n) { return Math.round(+n); }).join(', ') : fallback;
        }

        function px(value, fallback) {
            if (!value) return fallback;
            probe.style.borderRadius = '';
            probe.style.borderRadius = value;
            var r = parseFloat(getComputedStyle(probe).borderTopLeftRadius);
            return isNaN(r) ? fallback : r;
        }

        var t = {
            accent: rgb(v('--jf-palette-primary-main'), '200, 169, 110'),
            accentText: rgb(v('--jf-palette-primary-contrastText'), '20, 20, 20'),
            text: rgb(v('--jf-palette-text-primary') || bodyStyle.color, '242, 242, 242'),
            textDim: color(v('--jf-palette-text-secondary')) || 'rgba(242, 242, 242, 0.7)',
            bg: rgb(v('--jf-palette-background-default') || bodyStyle.backgroundColor, '16, 16, 16'),
            glass: rgb(v('--abyss-glass-tint') || v('--jf-palette-background-paper'), '32, 32, 32'),
            error: rgb(v('--jf-palette-error-main'), '198, 40, 40'),
            radius: Math.max(px(v('--abyss-radius') || v('--jf-card-borderRadius'), 12), 10) + 'px',
            blur: v('--abyss-glass-blur') || '16px',
            backdropBlur: v('--abyss-backdrop-blur') || '24px'
        };
        probe.remove();
        var c = t.bg.split(',').map(Number);
        t.dark = 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2] < 128;
        return t;
    }

    function applyTheme() {
        var t = themeTokens();
        var s = ui.root.style;
        s.setProperty('--sr-accent', t.accent);
        s.setProperty('--sr-accent-text', t.accentText);
        s.setProperty('--sr-text', t.text);
        s.setProperty('--sr-text-dim', t.textDim);
        s.setProperty('--sr-bg', t.bg);
        s.setProperty('--sr-glass', t.glass);
        s.setProperty('--sr-error', t.error);
        s.setProperty('--sr-radius', t.radius);
        s.setProperty('--sr-blur', t.blur);
        s.setProperty('--sr-backdrop-blur', t.backdropBlur);
        ui.root.classList.toggle('sr-light', !t.dark);
    }

    // ---------- Styles ----------

    function injectStyles() {
        if (document.getElementById('sr-styles')) return;
        var glass = 'background:rgba(var(--sr-glass),.55);-webkit-backdrop-filter:blur(var(--sr-blur));backdrop-filter:blur(var(--sr-blur));border:1px solid rgba(var(--sr-text),.1)';
        var css = [
            '.sr-header-plain{display:inline-flex;align-items:center;justify-content:center;width:48px;height:48px;padding:0;border:0;border-radius:50%;background:transparent;color:inherit;cursor:pointer}',
            '.sr-header-btn{flex:0 0 auto;cursor:pointer}',
            '.sr-header-plain svg{width:26px;height:26px}',
            '.sr-root{--sr-accent:200,169,110;--sr-accent-text:20,20,20;--sr-text:242,242,242;--sr-text-dim:rgba(242,242,242,.7);--sr-bg:16,16,16;--sr-glass:32,32,32;--sr-error:198,40,40;--sr-radius:12px;--sr-blur:16px;--sr-backdrop-blur:24px;--sr-warm:245,183,112;'
                + 'position:fixed;inset:0;z-index:100000;display:flex;flex-direction:column;color:rgb(var(--sr-text));font-family:inherit;font-size:18px;line-height:1.35;'
                + 'background:rgba(var(--sr-bg),.74);-webkit-backdrop-filter:blur(var(--sr-backdrop-blur)) saturate(1.15);backdrop-filter:blur(var(--sr-backdrop-blur)) saturate(1.15)}',
            '.sr-root.sr-light{--sr-warm:150,86,14}',
            '.sr-root[hidden],.sr-root [hidden]{display:none!important}',
            '.sr-root *{box-sizing:border-box}',
            '.sr-root button,.sr-root input{font-family:inherit}',
            '.sr-root :focus-visible{outline:3px solid rgba(var(--sr-accent),.75);outline-offset:2px}',
            '.sr-top{display:flex;align-items:center;gap:14px;flex-wrap:wrap;padding:18px max(16px,3vw) 10px}',
            '.sr-tabs{display:flex;gap:4px;padding:5px;border-radius:999px;' + glass + '}',
            '.sr-tab{min-height:50px;padding:0 24px;border:0;border-radius:999px;background:transparent;color:var(--sr-text-dim);font-size:19px;font-weight:600;cursor:pointer}',
            '.sr-tab:hover{background:rgba(var(--sr-text),.08);color:rgb(var(--sr-text))}',
            '.sr-tab[aria-selected="true"]{background:rgb(var(--sr-accent));color:rgb(var(--sr-accent-text))}',
            '.sr-rights{display:flex;gap:8px;flex-wrap:wrap;margin-left:auto}',
            '.sr-chip{padding:8px 16px;border-radius:999px;' + glass + ';border-color:rgba(var(--sr-accent),.45);color:rgb(var(--sr-accent));font-size:16px;font-weight:600;white-space:nowrap}',
            '.sr-chip.sr-muted{border-color:rgba(var(--sr-text),.16);color:var(--sr-text-dim)}',
            '.sr-close{width:56px;height:56px;border-radius:50%;' + glass + ';color:rgb(var(--sr-text));cursor:pointer;display:inline-flex;align-items:center;justify-content:center;flex:0 0 auto;margin-left:auto}',
            '.sr-rights+.sr-close{margin-left:0}',
            '.sr-close svg{width:30px;height:30px}',
            '.sr-close:hover{background:rgba(var(--sr-text),.16)}',
            '.sr-body{flex:1;overflow:auto;padding:12px max(16px,3vw) 40px}',
            '.sr-input{width:100%;height:62px;padding:0 26px;border-radius:999px;' + glass + ';border-color:rgba(var(--sr-text),.14);color:rgb(var(--sr-text));font-size:22px}',
            '.sr-input::placeholder{color:var(--sr-text-dim)}',
            '.sr-input:focus{outline:none;border-color:rgba(var(--sr-accent),.55);box-shadow:0 0 0 3px rgba(var(--sr-accent),.14)}',
            '.sr-msg{padding:28px 8px;font-size:20px;color:var(--sr-text-dim)}',
            '.sr-msg:empty{display:none}',
            '.sr-msg.sr-big{text-align:center;font-size:24px;padding:80px 16px;color:rgb(var(--sr-text))}',
            '.sr-grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(190px,1fr));gap:22px;margin-top:22px}',
            '.sr-card{display:flex;flex-direction:column;border-radius:var(--sr-radius);overflow:hidden;' + glass + ';border-color:rgba(var(--sr-text),.08)}',
            '.sr-poster{aspect-ratio:2/3;background:rgba(var(--sr-text),.06);display:flex;align-items:center;justify-content:center;color:var(--sr-text-dim);font-size:16px;text-align:center}',
            '.sr-poster img{width:100%;height:100%;object-fit:cover;display:block}',
            '.sr-poster-text{padding:10px}',
            '.sr-info{display:flex;flex-direction:column;gap:8px;padding:12px 12px 14px;flex:1}',
            '.sr-title{font-size:19px;font-weight:700;line-height:1.25;overflow-wrap:anywhere}',
            '.sr-meta{font-size:16px;color:var(--sr-text-dim)}',
            '.sr-status{align-self:flex-start;padding:4px 13px;border-radius:999px;font-size:16px;font-weight:700;border:1px solid transparent}',
            '.sr-st-available{background:rgb(var(--sr-accent));color:rgb(var(--sr-accent-text))}',
            '.sr-st-partial{border-color:rgba(var(--sr-accent),.6);color:rgb(var(--sr-accent))}',
            '.sr-st-processing,.sr-st-approved{background:rgba(var(--sr-warm),.18);border-color:rgba(var(--sr-warm),.45);color:rgb(var(--sr-warm))}',
            '.sr-st-pending{background:rgba(var(--sr-text),.12);color:rgb(var(--sr-text))}',
            '.sr-st-blocked,.sr-st-declined,.sr-st-failed,.sr-st-error{background:rgba(var(--sr-error),.9);color:#fff}',
            '.sr-actions{display:flex;flex-direction:column;gap:8px;margin-top:auto;padding-top:4px}',
            '.sr-btn{min-height:52px;padding:0 18px;border:1px solid rgba(var(--sr-text),.18);border-radius:var(--sr-radius);background:rgb(var(--sr-accent));color:rgb(var(--sr-accent-text));font-size:18px;font-weight:700;cursor:pointer;box-shadow:0 0 22px 1px rgba(var(--sr-accent),.18)}',
            '.sr-btn:hover{filter:brightness(1.1)}',
            '.sr-btn.sr-ghost{background:rgba(var(--sr-glass),.8);color:rgb(var(--sr-text));box-shadow:none}',
            '.sr-btn.sr-ghost:hover{background:rgba(var(--sr-text),.16);filter:none}',
            '.sr-btn[disabled]{opacity:.5;cursor:default;filter:none;box-shadow:none}',
            '.sr-more{display:block;margin:28px auto 0;min-width:260px}',
            '.sr-list{display:flex;flex-direction:column;gap:12px}',
            '.sr-row{display:flex;align-items:center;gap:16px;padding:10px;border-radius:var(--sr-radius);' + glass + ';border-color:rgba(var(--sr-text),.08)}',
            '.sr-thumb{width:72px;flex:0 0 72px;aspect-ratio:2/3;border-radius:calc(var(--sr-radius) * .7);background:rgba(var(--sr-text),.06);overflow:hidden}',
            '.sr-thumb img{width:100%;height:100%;object-fit:cover;display:block}',
            '.sr-row .sr-text{flex:1;min-width:0;display:flex;flex-direction:column;gap:6px}',
            '.sr-row .sr-btn{min-width:120px}',
            '@media (max-width:600px){.sr-root{font-size:17px}.sr-top{padding:12px 12px 6px;gap:10px}.sr-body{padding:12px 12px 32px}'
                + '.sr-grid{grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:14px}'
                + '.sr-tab{padding:0 14px;font-size:17px}'
                + '.sr-close,.sr-rights+.sr-close{order:2;margin-left:auto;width:52px;height:52px}'
                + '.sr-rights{order:3;margin-left:0;width:100%}.sr-row{flex-wrap:wrap}.sr-row .sr-btn{width:100%}}'
        ].join('\n');
        var style = el('style');
        style.id = 'sr-styles';
        style.textContent = css;
        document.head.appendChild(style);
    }

    // ---------- Bouton dans l'en-tête ----------

    function findSearchButton() {
        return document.querySelector('.MuiToolbar-root a[href^="#/search"]')
            || document.querySelector('.skinHeader .headerSearchButton')
            || document.querySelector('a[href^="#/search"][aria-label]');
    }

    // Le bouton reprend les classes de la loupe voisine : il a donc exactement le style que lui donne le thème.
    function buildHeaderButton(anchor) {
        var button = el('button');
        button.type = 'button';
        var classes = (anchor.getAttribute('class') || '').split(/\s+/).filter(function (c) {
            return c && !/^(Mui-disabled|Mui-focusVisible|headerSearchButton|hide|active)$/.test(c);
        });
        button.className = classes.concat(classes.length ? ['sr-header-btn'] : ['sr-header-btn', 'sr-header-plain']).join(' ');
        button.title = 'Demandes';
        button.setAttribute('aria-label', 'Demandes');

        var svgRef = anchor.querySelector('svg');
        var fontRef = anchor.querySelector('[class*="material-icons"]');
        if (!svgRef && fontRef) {
            var icon = el('span', fontRef.className.split(/\s+/).filter(function (c) {
                return /material-icons/.test(c);
            }).concat('library_add').join(' '));
            icon.setAttribute('aria-hidden', 'true');
            button.appendChild(icon);
        } else {
            button.innerHTML = ICON_REQUEST;
            if (svgRef && svgRef.getAttribute('class')) button.firstChild.setAttribute('class', svgRef.getAttribute('class'));
        }
        button.addEventListener('click', openOverlay);
        return button;
    }

    function ensureHeaderButton() {
        var existing = document.querySelector('.sr-header-btn');
        var c = client();
        if (!c || !me || !me.configured) {
            if (existing) existing.remove();
            return;
        }

        var anchor = findSearchButton();
        if (!anchor || !anchor.parentNode) return;
        if (existing && existing.nextElementSibling === anchor) return;
        if (existing) existing.remove();
        anchor.parentNode.insertBefore(buildHeaderButton(anchor), anchor);
    }

    var scheduled = false;
    function schedule() {
        if (scheduled) return;
        scheduled = true;
        window.requestAnimationFrame(function () {
            scheduled = false;
            tick();
        });
    }

    function tick() {
        var c = client();
        if (!c) {
            me = null;
            meUser = null;
            ensureHeaderButton();
            if (ui && !ui.root.hidden) closeOverlay();
            return;
        }
        if (c.getCurrentUserId() !== meUser && !meLoading) {
            me = null;
            if (ui) resetOverlay();
            loadMe();
        }
        ensureHeaderButton();
    }

    // ---------- Fenêtre ----------

    function buildOverlay() {
        injectStyles();
        var root = el('div', 'sr-root');
        root.hidden = true;
        root.setAttribute('role', 'dialog');
        root.setAttribute('aria-modal', 'true');
        root.setAttribute('aria-label', 'Demandes');

        var top = el('div', 'sr-top');
        var tabs = el('div', 'sr-tabs');
        tabs.setAttribute('role', 'tablist');
        var tabSearch = el('button', 'sr-tab', 'Rechercher');
        var tabMine = el('button', 'sr-tab', 'Mes demandes');
        [tabSearch, tabMine].forEach(function (t) {
            t.type = 'button';
            t.setAttribute('role', 'tab');
            tabs.appendChild(t);
        });
        var rightsBox = el('div', 'sr-rights');
        var close = el('button', 'sr-close');
        close.type = 'button';
        close.title = 'Fermer';
        close.setAttribute('aria-label', 'Fermer');
        close.innerHTML = ICON_CLOSE;
        top.appendChild(tabs);
        top.appendChild(rightsBox);
        top.appendChild(close);

        var body = el('div', 'sr-body');
        var notice = el('div', 'sr-msg sr-big');

        var viewSearch = el('div', 'sr-view');
        var input = el('input', 'sr-input');
        input.type = 'text';
        input.setAttribute('enterkeyhint', 'search');
        input.spellcheck = false;
        input.placeholder = 'Film ou série';
        input.autocomplete = 'off';
        input.setAttribute('aria-label', 'Film ou série');
        var searchMsg = el('div', 'sr-msg');
        searchMsg.setAttribute('role', 'status');
        var grid = el('div', 'sr-grid');
        var more = el('button', 'sr-btn sr-ghost sr-more', 'Plus de résultats');
        more.type = 'button';
        more.hidden = true;
        viewSearch.appendChild(input);
        viewSearch.appendChild(searchMsg);
        viewSearch.appendChild(grid);
        viewSearch.appendChild(more);

        var viewMine = el('div', 'sr-view');
        var mineMsg = el('div', 'sr-msg');
        mineMsg.setAttribute('role', 'status');
        var list = el('div', 'sr-list');
        viewMine.appendChild(mineMsg);
        viewMine.appendChild(list);

        body.appendChild(notice);
        body.appendChild(viewSearch);
        body.appendChild(viewMine);
        root.appendChild(top);
        root.appendChild(body);
        document.body.appendChild(root);

        ui = {
            root: root, tabs: tabs, tabSearch: tabSearch, tabMine: tabMine, rights: rightsBox, close: close,
            notice: notice, viewSearch: viewSearch, viewMine: viewMine, input: input, searchMsg: searchMsg,
            grid: grid, more: more, mineMsg: mineMsg, list: list, current: 'search'
        };

        close.addEventListener('click', closeOverlay);
        tabSearch.addEventListener('click', function () { showView('search'); });
        tabMine.addEventListener('click', function () { showView('mine'); });
        more.addEventListener('click', function () { runSearch(search.query, search.page + 1); });
        input.addEventListener('input', function () {
            window.clearTimeout(search.timer);
            var q = input.value.trim();
            if (q.length < 2) {
                search.token++;
                search.query = '';
                grid.textContent = '';
                searchMsg.textContent = '';
                more.hidden = true;
                return;
            }
            search.timer = window.setTimeout(function () { runSearch(q, 1); }, 450);
        });
        input.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                window.clearTimeout(search.timer);
                var q = input.value.trim();
                if (q) runSearch(q, 1);
            }
        });
        grid.addEventListener('click', onCardClick);
        list.addEventListener('click', onCardClick);

        // Empêche les raccourcis clavier de Jellyfin (Échap = retour, etc.) pendant que la fenêtre est ouverte.
        root.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') {
                e.preventDefault();
                closeOverlay();
            }
            e.stopPropagation();
        });
    }

    function resetOverlay() {
        window.clearTimeout(search.timer);
        search = { query: '', page: 0, totalPages: 0, items: [], token: search.token + 1, timer: 0 };
        mineToken++;
        ui.input.value = '';
        ui.grid.textContent = '';
        ui.searchMsg.textContent = '';
        ui.more.hidden = true;
        ui.list.textContent = '';
        ui.mineMsg.textContent = '';
        ui.current = 'search';
    }

    function openOverlay() {
        if (!ui) buildOverlay();
        lastFocus = document.activeElement;
        applyTheme();
        ui.root.hidden = false;
        document.documentElement.style.overflow = 'hidden';
        if (!me || me.error) loadMe();
        showView(ui.current);
    }

    function closeOverlay() {
        if (!ui || ui.root.hidden) return;
        ui.root.hidden = true;
        document.documentElement.style.overflow = '';
        if (lastFocus && document.contains(lastFocus)) lastFocus.focus();
    }

    function renderRights() {
        if (!ui) return false;
        var box = ui.rights;
        box.textContent = '';
        var ready = !!(me && me.linked && !me.error);
        ui.tabs.hidden = !ready;
        ui.notice.textContent = !me ? '…'
            : me.error ? 'Seerr injoignable'
            : !me.configured ? 'Seerr non configuré'
            : !me.linked ? 'Compte Seerr non lié'
            : '';
        if (!ready) {
            ui.viewSearch.hidden = true;
            ui.viewMine.hidden = true;
            return false;
        }

        var movie = rights('movie');
        var tv = rights('tv');
        var auto = movie.autoApprove && tv.autoApprove ? 'Validation auto'
            : movie.autoApprove ? 'Validation auto : films'
            : tv.autoApprove ? 'Validation auto : séries'
            : null;
        box.appendChild(el('span', 'sr-chip' + (auto ? '' : ' sr-muted'), auto || 'Validation manuelle'));
        if (movie.quotaLimit) box.appendChild(el('span', 'sr-chip sr-muted', 'Films ' + movie.quotaRemaining + '/' + movie.quotaLimit));
        if (tv.quotaLimit) box.appendChild(el('span', 'sr-chip sr-muted', 'Séries ' + tv.quotaRemaining + '/' + tv.quotaLimit));
        return true;
    }

    function showView(name) {
        if (!renderRights()) return;
        var isSearch = name !== 'mine';
        ui.current = isSearch ? 'search' : 'mine';
        ui.viewSearch.hidden = !isSearch;
        ui.viewMine.hidden = isSearch;
        ui.tabSearch.setAttribute('aria-selected', String(isSearch));
        ui.tabMine.setAttribute('aria-selected', String(!isSearch));
        if (isSearch) {
            ui.input.focus();
        } else {
            loadMine();
        }
    }

    // ---------- Recherche ----------

    function runSearch(query, page) {
        var token = ++search.token;
        if (page === 1) {
            search.items = [];
            ui.grid.textContent = '';
        }
        ui.more.hidden = true;
        ui.searchMsg.textContent = 'Recherche…';
        call('GET', 'Search?query=' + encodeURIComponent(query) + '&page=' + page).then(function (data) {
            if (token !== search.token) return;
            search.query = query;
            search.page = data.page || page;
            search.totalPages = data.totalPages || 0;
            data.results.forEach(function (item) {
                search.items.push(item);
                ui.grid.appendChild(renderCard(item));
            });
            ui.searchMsg.textContent = search.items.length ? '' : 'Aucun résultat';
            ui.more.hidden = search.page >= search.totalPages;
        }, function (err) {
            if (token !== search.token) return;
            ui.searchMsg.textContent = err.message;
        });
    }

    function poster(path, size) {
        if (!path) return null;
        var img = el('img');
        img.loading = 'lazy';
        img.alt = '';
        img.src = size + path;
        return img;
    }

    function renderCard(item) {
        var card = el('div', 'sr-card');
        card.__item = item;
        var box = el('div', 'sr-poster');
        var img = poster(item.poster, POSTER);
        box.appendChild(img || el('span', 'sr-poster-text', item.title));
        card.appendChild(box);
        var info = el('div', 'sr-info');
        info.appendChild(el('div', 'sr-title', item.title));
        info.appendChild(el('div', 'sr-meta', typeLabel(item) + (item.year ? ' · ' + item.year : '')));
        fillState(info, item);
        card.appendChild(info);
        return card;
    }

    function fillState(info, item) {
        Array.prototype.slice.call(info.querySelectorAll('.sr-status,.sr-actions')).forEach(function (n) { n.remove(); });

        var label = item.error || LABELS[item.status];
        if (label) info.appendChild(el('div', 'sr-status sr-st-' + (item.error ? 'error' : item.status), label));

        var actions = el('div', 'sr-actions');
        var r = rights(item.type);
        var requestable = item.status === 'none' || (item.status === 'partial' && item.type === 'tv');
        if (requestable) {
            var ask = el('button', 'sr-btn', r.canRequest ? (item.busy ? '…' : 'Demander') : 'Non autorisé');
            ask.type = 'button';
            ask.setAttribute('data-act', 'request');
            ask.disabled = !r.canRequest || !!item.busy;
            actions.appendChild(ask);
        }
        if (item.jellyfinId && (item.status === 'available' || item.status === 'partial')) {
            var watch = el('button', 'sr-btn sr-ghost', 'Voir');
            watch.type = 'button';
            watch.setAttribute('data-act', 'open');
            actions.appendChild(watch);
        }
        if (actions.childNodes.length) info.appendChild(actions);
    }

    function onCardClick(e) {
        var button = e.target.closest('[data-act]');
        if (!button) return;
        var card = button.closest('.sr-card,.sr-row');
        var item = card && card.__item;
        if (!item) return;
        if (button.getAttribute('data-act') === 'open') {
            openInJellyfin(item.jellyfinId);
            return;
        }

        var info = card.querySelector('.sr-info');
        item.busy = true;
        item.error = null;
        fillState(info, item);
        call('POST', 'Request', { type: item.type, id: item.id }).then(function (result) {
            item.status = result.status === 'approved' ? 'approved' : 'pending';
        }, function (err) {
            if (err.message === 'Déjà demandé') item.status = 'pending';
            else item.error = err.message;
        }).then(function () {
            item.busy = false;
            fillState(info, item);
            var focusTarget = info.querySelector('button') || info.querySelector('.sr-status');
            if (focusTarget && focusTarget.tagName === 'BUTTON') focusTarget.focus();
            if (me && me.linked) loadMe();
        });
    }

    // ---------- Mes demandes ----------

    function loadMine() {
        var token = ++mineToken;
        ui.mineMsg.textContent = '…';
        call('GET', 'Requests').then(function (data) {
            if (token !== mineToken) return;
            ui.list.textContent = '';
            data.results.forEach(function (item) {
                var row = el('div', 'sr-row');
                row.__item = item;
                var thumb = el('div', 'sr-thumb');
                var img = poster(item.poster, THUMB);
                if (img) thumb.appendChild(img);
                row.appendChild(thumb);
                var text = el('div', 'sr-text');
                text.appendChild(el('div', 'sr-title', item.title));
                var date = item.date ? new Date(item.date).toLocaleDateString('fr-FR') : '';
                text.appendChild(el('div', 'sr-meta', [typeLabel(item), item.year, date].filter(Boolean).join(' · ')));
                text.appendChild(el('div', 'sr-status sr-st-' + item.status, LABELS[item.status] || item.status));
                row.appendChild(text);
                if (item.jellyfinId && (item.status === 'available' || item.status === 'partial')) {
                    var watch = el('button', 'sr-btn sr-ghost', 'Voir');
                    watch.type = 'button';
                    watch.setAttribute('data-act', 'open');
                    row.appendChild(watch);
                }
                ui.list.appendChild(row);
            });
            ui.mineMsg.textContent = data.results.length ? '' : 'Aucune demande';
        }, function (err) {
            if (token !== mineToken) return;
            ui.mineMsg.textContent = err.message;
        });
    }

    // ---------- Démarrage ----------

    function start() {
        injectStyles();
        new MutationObserver(schedule).observe(document.body, { childList: true, subtree: true });
        window.addEventListener('hashchange', function () {
            closeOverlay();
            schedule();
        });
        schedule();
    }

    if (document.body) start();
    else document.addEventListener('DOMContentLoaded', start);
})();
