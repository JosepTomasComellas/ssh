// Client del terminal. Sense dependències a part d'xterm.js. Cap contingut de terminal, fitxer o
// porta-retalls es desa ni s'envia enlloc més que al servidor SSH/SFTP configurat.
(function () {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const enc = new TextEncoder();
  const headers = { 'X-Requested-With': 'WebSsh' };

  const statusEl = $('status');
  const errorEl = $('terminal-error');
  const select = $('session-select');
  const btn = {
    newSession: $('btn-new'), connect: $('btn-connect'), disconnect: $('btn-disconnect'),
    close: $('btn-close'), copyVisible: $('btn-copy-visible'), copyAll: $('btn-copy-all'),
  };

  const term = new window.Terminal({
    cursorBlink: true,
    scrollback: 5000,
    fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace',
    fontSize: 15,
    convertEol: false,
    allowProposedApi: false,
    // Barra de desplaçament vertical amb contrast suficient sobre el fons negre.
    theme: {
      scrollbarSliderBackground: 'rgba(255, 255, 255, 0.30)',
      scrollbarSliderHoverBackground: 'rgba(255, 255, 255, 0.45)',
      scrollbarSliderActiveBackground: 'rgba(255, 255, 255, 0.60)',
    },
  });
  const fit = new window.FitAddon.FitAddon();
  term.loadAddon(fit);
  term.open($('terminal'));
  fit.fit();

  let ws = null;
  let currentId = null;
  let manualClose = false;
  let retries = 0;

  // Estat: regió viva oculta (lectors de pantalla), text visible al calaix i punt de color al botó «Menú».
  const statusText = $('status-text');
  const connDot = $('conn-dot');
  const setStatus = (text) => { statusEl.textContent = text; statusText.textContent = text; };
  // Avisos puntuals (copiat, modes...): només per a lectors de pantalla; no canvien l'estat visible.
  const announce = (text) => { statusEl.textContent = text; };
  const setDot = (state) => { connDot.dataset.state = state; }; // off | busy | on | error
  const setConnected = (on) => {
    btn.connect.disabled = on;
    btn.disconnect.disabled = !on;
    setDot(on ? 'on' : 'off');
  };

  // Errors: s'acumulen a la campana de la barra superior (historial) i s'anuncien per la regió role=alert.
  // showError('') no esborra res: l'historial només el buida l'usuari amb «Esborra».
  const errorsBtn = $('btn-errors');
  const errorsCount = $('errors-count');
  const errorsList = $('errors-list');
  const errorsPanel = $('errors-panel');
  const MAX_ERRORS = 20;
  const renderErrorCount = () => {
    const n = errorsList.children.length;
    errorsBtn.hidden = n === 0;
    errorsCount.textContent = n > 9 ? '9+' : String(n);
    errorsBtn.setAttribute('aria-label', n === 1 ? 'Errors: 1 missatge' : 'Errors: ' + n + ' missatges');
  };
  const showError = (text) => {
    if (!text) return;
    const li = document.createElement('li');
    const time = document.createElement('time');
    const now = new Date();
    time.dateTime = now.toISOString();
    time.textContent = now.toLocaleTimeString('ca');
    li.append(time, document.createTextNode(text));
    errorsList.prepend(li);
    while (errorsList.children.length > MAX_ERRORS) errorsList.lastElementChild.remove();
    renderErrorCount();
    // Es buida abans d'escriure perquè un missatge repetit també s'anunciï.
    errorEl.textContent = '';
    requestAnimationFrame(() => { errorEl.textContent = text; });
  };
  $('btn-errors-clear').addEventListener('click', () => {
    errorsList.replaceChildren();
    errorEl.textContent = '';
    errorsPanel.hidePopover();
    renderErrorCount();
    term.focus(); // la campana desapareix: el focus torna al terminal
  });
  // El panell es col·loca just sota la barra superior (que pot ocupar dues files en pantalles estretes).
  errorsPanel.addEventListener('beforetoggle', (ev) => {
    if (ev.newState === 'open') errorsPanel.style.top = Math.round(document.querySelector('.appbar').getBoundingClientRect().bottom + 6) + 'px';
  });

  async function api(method, url, body) {
    const res = await fetch(url, { method, headers, credentials: 'same-origin', body });
    return res;
  }

  async function refreshSessions(selectId) {
    const res = await api('GET', '/api/sessions');
    if (!res.ok) { showError('No s\'han pogut carregar les sessions.'); return; }
    const list = await res.json();
    select.replaceChildren(...list.map((s, i) => {
      const o = document.createElement('option');
      o.value = s.id;
      o.textContent = 'Sessió ' + (i + 1) + (s.attached ? ' (connectada)' : '') + ' · ' + s.id.slice(0, 8);
      return o;
    }));
    if (selectId) select.value = selectId;
  }

  async function newSession() {
    showError('');
    const res = await api('POST', '/api/sessions');
    if (res.status === 409) { showError('El teu compte no té cap identitat SSH assignada. Demana-ho a un administrador.'); return; }
    if (res.status === 429) { showError('Has arribat al límit de sessions simultànies.'); return; }
    if (!res.ok) { showError('No s\'ha pogut crear la sessió.'); return; }
    const { id } = await res.json();
    await refreshSessions(id);
    connect(id);
  }

  // Quan el WebSocket no arriba a obrir-se, el navegador no diu per què: es demana al servidor una diagnosi
  // (només categories segures, mai detalls del servidor ni de la credencial).
  const REASONS = {
    ok: 'El servidor SSH respon correctament, però el WebSocket no s\'obre: revisa el proxy (Traefik/Nginx) i els orígens permesos.',
    unreachable: 'L\'app no arriba al servidor SSH (port, adreça o firewall). Avisa l\'administrador.',
    hostkey: 'La clau del servidor SSH no coincideix amb la configurada (known_hosts). Avisa l\'administrador.',
    authfailed: 'El servidor SSH no accepta la clau d\'aquesta identitat (clau no autoritzada, compte incorrecte o restricció from=).',
    other: 'Error inesperat en connectar amb el servidor SSH. Avisa l\'administrador.',
    'no-identity': 'El teu compte no té cap identitat SSH assignada. Demana-ho a un administrador.',
    'not-found': 'Aquesta sessió ja no existeix. Crea\'n una de nova.',
    cooldown: 'Espera uns segons abans de tornar-ho a provar.',
  };

  async function diagnose(id) {
    setStatus('Connexió fallida');
    setDot('error');
    try {
      const res = await api('POST', '/api/sessions/' + id + '/diagnose');
      const body = await res.json().catch(() => ({}));
      const reason = res.status === 404 ? 'not-found' : res.status === 429 ? 'cooldown' : (body.reason || 'other');
      showError((REASONS[reason] || REASONS.other) + ' [codi: ' + reason + ']');
    } catch (_) {
      showError('No s\'ha pogut connectar. Comprova la teva connexió i torna-ho a provar.');
    }
  }
  function connect(id) {
    if (!id) { showError('Tria o crea una sessió.'); return; }
    disconnect(true);
    showError('');
    currentId = id;
    manualClose = false;
    setStatus('Connectant…');
    setDot('busy');
    const proto = location.protocol === 'https:' ? 'wss' : 'ws';
    let opened = false;
    ws = new WebSocket(proto + '://' + location.host + '/ws/terminal/' + id);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => {
      opened = true;
      retries = 0;
      setConnected(true);
      setStatus('Connectat');
      $('session-id').textContent = id.slice(0, 8);
      term.reset();
      fit.fit();
      sendResize();
      term.focus();
    };
    ws.onmessage = (ev) => { term.write(new Uint8Array(ev.data)); };
    ws.onclose = () => {
      setConnected(false);
      ws = null;
      if (manualClose) { setStatus('Desconnectat'); return; }
      if (!opened) { diagnose(id); return; } // no s'ha arribat a connectar: reintentar no serveix de res
      if (retries < 3) {
        retries += 1;
        setStatus('Connexió perduda. Reintentant (' + retries + '/3)…');
        setDot('busy');
        setTimeout(() => connect(id), 1000 * retries);
      } else {
        setStatus('Connexió perduda');
        setDot('error');
        showError('No s\'ha pogut reconnectar. Prem «Connecta» per tornar-ho a provar.');
      }
    };
    ws.onerror = () => { /* onclose gestiona l'estat */ };
  }

  function disconnect(silent) {
    manualClose = true;
    if (ws) { try { ws.close(1000, 'client'); } catch (_) { /* ja tancat */ } }
    if (!silent) setStatus('Desconnectat');
  }

  function sendResize() {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
    }
  }

  // Evita la trampa de teclat (WCAG 2.1.2): xterm consumeix Tab per enviar-lo a la shell.
  let tabMovesFocus = false;
  const tabBtn = $('btn-tabfocus');
  const setTabMode = (on) => {
    tabMovesFocus = on;
    tabBtn.setAttribute('aria-pressed', String(on));
    announce(on ? 'Tab mou el focus fora del terminal' : 'Tab s\'envia a la shell');
  };
  tabBtn.addEventListener('click', () => setTabMode(!tabMovesFocus));
  term.attachCustomKeyEventHandler((ev) => {
    if (ev.type === 'keydown' && ev.ctrlKey && ev.shiftKey && ev.key.toLowerCase() === 'm') {
      setTabMode(!tabMovesFocus);
      return false;
    }
    if (ev.type === 'keydown' && ev.ctrlKey && ev.shiftKey && !ev.altKey && ev.key.toLowerCase() === 'c') {
      ev.preventDefault();
      copySelection(false);
      return false;
    }
    if (tabMovesFocus && ev.key === 'Tab') return false; // el navegador mou el focus
    return true;
  });

  const sendInput = (data) => {
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(enc.encode(data));
  };
  term.onData(sendInput);

  // Preferències d'interfície (no sensibles) desades al navegador.
  const prefs = {
    get: (k) => { try { return localStorage.getItem('webssh.' + k) === '1'; } catch (_) { return false; } },
    set: (k, on) => { try { localStorage.setItem('webssh.' + k, on ? '1' : '0'); } catch (_) { /* sense emmagatzematge */ } },
  };

  // Roda del ratolí. Per defecte desplaça el text (scrollback d'xterm). Amb el flag activat envia fletxa
  // amunt/avall a la shell per recórrer l'historial d'ordres; Maj+roda continua desplaçant el text.
  // Si una aplicació usa la pantalla alternativa, xterm ja converteix la roda en fletxes per si mateix.
  let wheelHistory = prefs.get('wheelHistory');
  let wheelAccum = 0;
  const WHEEL_STEP = 100; // px per línia d'historial (≈ un clic de roda)
  const wheelBtn = $('btn-wheel');
  const setWheelMode = (on, say) => {
    wheelHistory = on;
    wheelAccum = 0;
    wheelBtn.setAttribute('aria-pressed', String(on));
    prefs.set('wheelHistory', on);
    if (say) announce(on ? 'La roda recorre l\'historial d\'ordres' : 'La roda desplaça el text');
  };
  setWheelMode(wheelHistory, false);
  wheelBtn.addEventListener('click', () => setWheelMode(!wheelHistory, true));
  // En fase de captura al contenidor: s'executa abans que l'element de desplaçament d'xterm, que si no
  // consumiria la roda (i aturaria la propagació) sempre que hi ha scrollback.
  $('terminal').addEventListener('wheel', (ev) => {
    if (!wheelHistory || ev.shiftKey || ev.deltaY === 0) return;
    if (term.buffer.active.type !== 'normal') return;
    ev.preventDefault();
    ev.stopPropagation();
    const px = ev.deltaMode === 1 ? ev.deltaY * 33 : ev.deltaMode === 2 ? ev.deltaY * 33 * term.rows : ev.deltaY;
    wheelAccum += px;
    const steps = Math.trunc(wheelAccum / WHEEL_STEP);
    if (steps !== 0) {
      wheelAccum -= steps * WHEEL_STEP;
      const prefix = term.modes.applicationCursorKeysMode ? '\x1bO' : '\x1b[';
      sendInput((prefix + (steps < 0 ? 'A' : 'B')).repeat(Math.min(Math.abs(steps), 10)));
    }
  }, { capture: true, passive: false });
  term.onResize(sendResize);
  // El terminal omple l'espai disponible: es reajusta quan canvia la mida del contenidor (finestra,
  // panell de fitxers, calaix fixat...), no només en redimensionar la finestra.
  let resizeTimer = null;
  new ResizeObserver(() => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => fit.fit(), 50);
  }).observe($('terminal'));

  // «clear» dins tmux buida la pantalla i l'historial de tmux, però tmux no ho transmet al terminal exterior
  // (no envia ESC[3J): xterm.js conservaria el scrollback. Si després d'escriure el panell ha quedat en
  // blanc (tret de la primera fila, on torna a sortir l'indicador d'ordres, i de la línia d'estat de tmux)
  // i hi ha scrollback, ha estat un clear: s'esborra també el scrollback local. Ctrl+L té el mateix efecte.
  term.onWriteParsed(() => {
    const b = term.buffer.active;
    if (b.type !== 'normal' || b.baseY === 0) return;
    for (let y = 1; y < term.rows - 1; y++) {
      const line = b.getLine(b.baseY + y);
      if (line && line.translateToString(true).trim() !== '') return;
    }
    term.write('\x1b[3J');
  });

  btn.newSession.addEventListener('click', newSession);
  btn.connect.addEventListener('click', () => connect(select.value));
  btn.disconnect.addEventListener('click', () => disconnect(false));
  btn.close.addEventListener('click', async () => {
    const id = select.value;
    if (!id) return;
    disconnect(true);
    const res = await api('DELETE', '/api/sessions/' + id);
    if (!res.ok) showError('No s\'ha pogut tancar la sessió.');
    else setStatus('Sessió tancada');
    await refreshSessions();
  });

  // Porta-retalls: només per acció explícita de l'usuari (botó, drecera o clic dret); el contingut no es desa ni s'envia enlloc.
  async function copySelection(clearAfter) {
    const sel = term.getSelection();
    if (!sel) { announce('No hi ha cap selecció'); return; }
    try {
      await navigator.clipboard.writeText(sel);
      announce('Copiat');
      if (clearAfter) term.clearSelection();
    } catch (_) { showError('El navegador no ha permès copiar al porta-retalls.'); }
  }
  async function pasteFromClipboard() {
    try { term.paste(await navigator.clipboard.readText()); announce('Enganxat'); }
    catch (_) { showError('El navegador no ha permès llegir el porta-retalls. Prova Ctrl+Maj+V.'); }
  }
  // Copia el text del terminal: el que es veu (finestra actual) o tot l'historial (scrollback des de la darrera
  // neteja + pantalla). Les línies partides per l'ample del terminal es tornen a unir; s'exclou la línia
  // d'estat de tmux (darrera fila de la pantalla) i els espais i línies buides del final.
  function terminalText(all) {
    const b = term.buffer.active;
    const statusRow = b.baseY + term.rows - 1; // línia d'estat de tmux
    const from = all ? 0 : b.viewportY;
    const to = Math.min(all ? statusRow : b.viewportY + term.rows, statusRow); // exclusiu
    const lines = [];
    for (let y = from; y < to; y++) {
      const line = b.getLine(y);
      if (!line) continue;
      const text = line.translateToString(false); // sense retallar: una línia partida pot acabar en espai
      if (line.isWrapped && lines.length > 0 && y > from) lines[lines.length - 1] += text;
      else lines.push(text);
    }
    while (lines.length > 0 && lines[lines.length - 1].trim() === '') lines.pop();
    return lines.map((l) => l.replace(/\s+$/, '')).join('\n');
  }
  async function copyTerminal(all) {
    const text = terminalText(all);
    if (!text) { announce('No hi ha text per copiar'); return; }
    try {
      await navigator.clipboard.writeText(text);
      const n = text.split('\n').length;
      announce('Copiat: ' + n + (n === 1 ? ' línia' : ' línies'));
    } catch (_) { showError('El navegador no ha permès copiar al porta-retalls.'); }
  }
  btn.copyVisible.addEventListener('click', () => copyTerminal(false));
  btn.copyAll.addEventListener('click', () => copyTerminal(true));

  // Clic dret com a Windows Terminal/PuTTY: amb selecció la copia; sense selecció, enganxa.
  // Maj+clic dret obre el menú natiu del navegador.
  $('terminal').addEventListener('contextmenu', (ev) => {
    if (ev.shiftKey) return;
    ev.preventDefault();
    if (term.hasSelection()) copySelection(true); else pasteFromClipboard();
  });
  // ---- Fitxers ----
  const pathInput = $('files-path');
  const listEl = $('files-list');
  const filesStatus = $('files-status');
  const overwriteBox = $('overwrite-box');
  let pendingUpload = null;

  const join = (dir, name) => (dir ? dir.replace(/\/+$/, '') + '/' : '') + name;

  async function listFiles(keepStatus) {
    if (keepStatus !== true) filesStatus.textContent = '';
    const res = await api('GET', '/api/files/list?path=' + encodeURIComponent(pathInput.value));
    if (res.status === 400) { filesStatus.textContent = 'Ruta no permesa.'; return; }
    if (!res.ok) { filesStatus.textContent = 'No s\'ha pogut llistar la carpeta.'; return; }
    const items = await res.json();
    listEl.replaceChildren(...items.map((e) => {
      const li = document.createElement('li');
      if (e.directory) {
        const b = document.createElement('button');
        b.type = 'button';
        b.textContent = e.name + '/';
        b.addEventListener('click', () => { pathInput.value = join(pathInput.value, e.name); listFiles(); });
        li.append(b);
      } else if (e.link) {
        li.textContent = e.name + ' (enllaç simbòlic, no accessible)';
      } else {
        const a = document.createElement('a');
        a.href = '/api/files/download?path=' + encodeURIComponent(join(pathInput.value, e.name));
        a.textContent = e.name;
        a.setAttribute('download', e.name);
        li.append(a, document.createTextNode(' (' + e.size + ' B)'));
      }
      return li;
    }));
  }

  async function upload(file, overwrite) {
    const target = join(pathInput.value, file.name);
    const url = '/api/files/upload?path=' + encodeURIComponent(target) + '&overwrite=' + (overwrite ? 'true' : 'false');
    filesStatus.textContent = 'Pujant…';
    const res = await api('POST', url, file);
    if (res.status === 409) {
      const body = await res.json().catch(() => ({}));
      if (body.error === 'exists') { pendingUpload = file; overwriteBox.hidden = false; filesStatus.textContent = ''; return; }
      filesStatus.textContent = 'La destinació és una carpeta.'; return;
    }
    if (res.status === 413) { filesStatus.textContent = 'El fitxer supera la mida màxima permesa.'; return; }
    if (res.status === 400) { filesStatus.textContent = 'Nom o ruta no permesos.'; return; }
    if (!res.ok) { filesStatus.textContent = 'No s\'ha pogut pujar el fitxer.'; return; }
    await listFiles(true);
    filesStatus.textContent = 'Fitxer pujat.';
  }

  $('btn-files-list').addEventListener('click', () => listFiles());
  $('upload-file').addEventListener('change', (ev) => {
    const f = ev.target.files[0];
    if (f) upload(f, false);
    ev.target.value = '';
  });
  $('btn-overwrite').addEventListener('click', () => {
    overwriteBox.hidden = true;
    if (pendingUpload) { const f = pendingUpload; pendingUpload = null; upload(f, true); }
  });
  $('btn-overwrite-cancel').addEventListener('click', () => { overwriteBox.hidden = true; pendingUpload = null; filesStatus.textContent = 'Pujada cancel·lada.'; });

  window.addEventListener('beforeunload', () => { manualClose = true; if (ws) ws.close(1000, 'unload'); });

  // El panell de fitxers és amagat per defecte i es carrega només quan s'obre.
  const filesBtn = $('btn-files');
  const filesPanel = $('files-panel');
  const page = document.querySelector('.terminal-page');
  let filesLoaded = false;
  filesBtn.addEventListener('click', () => {
    const open = filesPanel.hidden;
    filesPanel.hidden = !open;
    page.classList.toggle('files-open', open);
    filesBtn.setAttribute('aria-expanded', String(open));
    if (open && !filesLoaded) { filesLoaded = true; listFiles(); }
    setTimeout(() => fit.fit(), 50); // el terminal canvia d'ample
  });

  // ---- Calaix de controls (dreta) ----
  // Sense fixar: popover manual amb role=dialog que es comporta com a modal (la resta queda inert).
  // Fixat: columna normal de la graella, sense popover ni role, i el botó «Menú» s'amaga.
  const drawer = $('terminal-drawer');
  const scroller = drawer.querySelector('.Drawer-scroller');
  const sheet = drawer.querySelector('.Drawer-sheet');
  const menuBtn = $('btn-menu');
  const pinBtn = $('btn-pin');
  const drawerCloseBtn = $('btn-drawer-close');
  let drawerOpen = false;
  let pinned = false;
  let focusAfterClose = null;

  // Fa inert tot el que queda fora del calaix (germans de cada avantpassat fins a <body>).
  const outsideDrawer = () => {
    const out = [];
    for (let el = drawer; el.parentElement && el !== document.body; el = el.parentElement) {
      for (const sib of el.parentElement.children) if (sib !== el && sib.tagName !== 'SCRIPT') out.push(sib);
    }
    return out;
  };
  const setOutsideInert = (on) => { for (const el of outsideDrawer()) el.inert = on; };

  function openDrawer() {
    if (pinned || drawerOpen) return;
    drawerOpen = true;
    focusAfterClose = menuBtn;
    drawer.showPopover();
    setOutsideInert(true);
    drawer.setAttribute('aria-modal', 'true');
    menuBtn.setAttribute('aria-expanded', 'true');
    drawerCloseBtn.focus({ preventScroll: true });
    // Llisca fins al full; scroll-behavior (CSS) decideix si és suau segons prefers-reduced-motion.
    scroller.scrollTo({ left: scroller.scrollWidth, behavior: 'auto' });
  }

  function closeDrawer(focusTarget) {
    if (!drawerOpen) return;
    if (focusTarget) focusAfterClose = focusTarget;
    if (scroller.scrollLeft <= 0) { onDrawerClosed(); return; }
    // No s'amaga aquí: l'observador ho fa quan el full ha sortit de la pantalla (així es veu l'animació).
    scroller.scrollTo({ left: 0, behavior: 'auto' });
  }

  function onDrawerClosed() {
    if (!drawerOpen) return; // l'observador també informa de «tancat» en carregar la pàgina
    drawerOpen = false;
    drawer.hidePopover();
    setOutsideInert(false);
    drawer.removeAttribute('aria-modal');
    menuBtn.setAttribute('aria-expanded', 'false');
    const target = focusAfterClose || menuBtn;
    focusAfterClose = null;
    if (target === 'terminal') term.focus(); else target.focus();
  }

  // Font de veritat de l'estat: si el full ha sortit del tot (lliscant, Esc, clic fora...), es tanca.
  const visibleThreshold = 1 / window.innerWidth;
  new IntersectionObserver((entries) => {
    const entry = entries.at(-1);
    if (!pinned && entry.intersectionRatio < visibleThreshold) onDrawerClosed();
  }, { root: drawer, threshold: [visibleThreshold, 1] }).observe(sheet);

  function setPinned(on) {
    if (on && drawerOpen) { // es tanca a l'instant: el calaix passa a ser columna
      drawerOpen = false;
      drawer.hidePopover();
      setOutsideInert(false);
      drawer.removeAttribute('aria-modal');
    }
    pinned = on;
    if (on) { drawer.removeAttribute('popover'); drawer.removeAttribute('role'); }
    else { drawer.setAttribute('popover', 'manual'); drawer.setAttribute('role', 'dialog'); }
    drawer.classList.toggle('is-pinned', on);
    page.classList.toggle('menu-pinned', on);
    pinBtn.setAttribute('aria-pressed', String(on));
    menuBtn.hidden = on;
    menuBtn.setAttribute('aria-expanded', 'false');
    prefs.set('drawerPinned', on);
    setTimeout(() => fit.fit(), 50); // el terminal canvia d'ample
  }

  menuBtn.addEventListener('click', openDrawer);
  drawerCloseBtn.addEventListener('click', () => closeDrawer(menuBtn));
  pinBtn.addEventListener('click', () => {
    setPinned(!pinned);
    (pinned ? pinBtn : menuBtn).focus();
  });
  // Clic a la zona enfosquida (fora del full): tanca.
  drawer.addEventListener('click', (ev) => { if (!pinned && !sheet.contains(ev.target)) closeDrawer(menuBtn); });
  // Accions que actuen sobre el terminal: sense fixar, tanquen el calaix i tornen el focus al terminal.
  // (Els gestors propis dels botons s'executen abans, en la fase de destinació.)
  sheet.addEventListener('click', (ev) => {
    if (!pinned && ev.target.closest('[data-closes]')) closeDrawer('terminal');
  });
  // Els popovers manuals no tanquen amb Esc: es gestiona aquí (el focus és dins el calaix).
  document.addEventListener('keydown', (ev) => {
    if (ev.key === 'Escape' && drawerOpen) { ev.preventDefault(); closeDrawer(menuBtn); }
  });

  setPinned(prefs.get('drawerPinned'));

  refreshSessions();
})();
