/* global ApiClient */
export default function(view) {
    let timer;
    let loading = false;
    let active = false;
    let revoked = false;
    let optionsLoaded = false;
    let saving = false;
    let currentBinding;
    const optionsForm = view.querySelector('#comoOptions');
    const addressForm = view.querySelector('#comoAddress');
    const addressInput = view.querySelector('#comoServerUrl');
    const addressStatus = view.querySelector('#comoAddressStatus');
    let addressLoaded = false;
    // Adresse, unter der der Admin Jellyfin gerade nutzt (inklusive Basis-Pfad); erreichbar für die eigenen Geräte.
    const here = () => { try { return (ApiClient.serverAddress && ApiClient.serverAddress()) || window.location.origin; } catch { return window.location.origin; } };
    const optionsStatus = view.querySelector('#comoOptionsStatus');
    const saveButton = view.querySelector('#comoSave');
    const user = view.querySelector('#comoUser');
    const button = view.querySelector('#comoPair');
    const status = view.querySelector('#comoStatus');
    const request = (path, data) => ApiClient.ajax({ type: data ? 'POST' : 'GET', url: ApiClient.getUrl('Como/' + path), dataType: 'json', contentType: 'application/json', ...(data ? { data: JSON.stringify(data) } : {}) });
    function show(result) {
        currentBinding = result;
        revoked = result.revoked;
        view.querySelector('#comoConnectionActions').hidden = !result.approved || result.revoked;
        optionsForm.hidden = !result.approved || result.revoked;
        addressForm.hidden = !result.approved || result.revoked;
        if (!addressLoaded && result.approved && !result.revoked) {
            addressLoaded = true;
            addressInput.value = result.serverUrl || here();
            // Noch keine Adresse gemeldet: die aktuelle einmal automatisch übernehmen, damit COMO ohne Eintragen funktioniert.
            if (!result.serverUrl) void request('Address', { url: addressInput.value }).then(() => { addressStatus.textContent = 'Adresse automatisch übernommen.'; }).catch(() => {});
        }
        if (!optionsLoaded && result.options && result.approved) {
            for (const input of optionsForm.querySelectorAll('input[name]')) input.checked = result.options[input.name] === true;
            const exclusions = view.querySelector('#comoExclusions');
            exclusions.replaceChildren();
            const legend = document.createElement('legend'); legend.textContent = 'Bibliotheken ausschließen'; exclusions.append(legend);
            for (const original of view.querySelectorAll('#comoLibraries input')) {
                if (!(result.libraries || []).some(id => id.replace(/-/g, '') === original.value.replace(/-/g, ''))) continue;
                const input = document.createElement('input'); input.type = 'checkbox'; input.value = original.value;
                input.checked = result.options.excludedLibraries.some(id => id.replace(/-/g, '') === input.value.replace(/-/g, ''));
                const label = document.createElement('label'); label.append(input, document.createTextNode(original.parentElement.textContent));
                const row = document.createElement('p'); row.append(label); exclusions.append(row);
            }
            optionsLoaded = true;
        }
        status.textContent = result.status + (result.queued ? ` · ${result.queued} Übertragungen warten` : '');
        button.disabled = loading || result.approved || !!result.code || !result.configured;
        user.disabled = result.approved || !!result.code;
        view.querySelector('#comoLibraries').disabled = result.approved || !!result.code;
        view.querySelector('#comoApproval').hidden = !result.code;
        view.querySelector('#comoCode').textContent = (result.code || '').match(/.{1,4}/g)?.join('-') || '';
        view.querySelector('#comoLink').href = result.code ? 'como://media-pair/' + encodeURIComponent(result.code) : '#';
    }
    async function libraries() {
        const selectedUser = user.value;
        const folders = await request('Libraries/' + encodeURIComponent(selectedUser));
        if (!active || user.value !== selectedUser) return;
        const fieldset = view.querySelector('#comoLibraries');
        fieldset.replaceChildren();
        const legend = document.createElement('legend'); legend.textContent = 'Bibliotheken'; fieldset.append(legend);
        for (const folder of folders) {
            const label = document.createElement('label');
            const input = document.createElement('input'); input.type = 'checkbox'; input.value = folder.id;
            label.append(input, document.createTextNode(' ' + folder.name));
            const row = document.createElement('p'); row.append(label); fieldset.append(row);
        }
    }
    async function refresh() {
        try { const result = await request('Status'); if (active) show(result); }
        catch { if (active) status.textContent = 'Plugin nicht erreichbar. Bitte erneut öffnen.'; }
    }
    user.addEventListener('change', () => { void libraries().catch(() => { status.textContent = 'Bibliotheken konnten nicht geladen werden.'; }); });
    button.addEventListener('click', async () => {
        if (loading) return;
        const selected = Array.from(view.querySelectorAll('#comoLibraries input:checked'), input => input.value);
        if (!selected.length) { status.textContent = 'Bitte mindestens eine Bibliothek auswählen.'; return; }
        if (revoked && !window.confirm('Neue Verbindung starten? Nicht mehr übertragbare Daten der widerrufenen Verbindung werden lokal verworfen.')) return;
        loading = true; button.disabled = true;
        try { show(await request('Pair', { user: user.value, libraries: selected })); }
        catch { status.textContent = 'Kopplung fehlgeschlagen. Auswahl und Verbindung prüfen; bestehende Verbindung zuerst in COMO trennen.'; }
        finally { loading = false; void refresh(); }
    });
    async function disconnect(reconnect) {
        if (loading || saving || !currentBinding) return;
        if (!window.confirm(reconnect
            ? 'Erneut verbinden? Die aktuelle Freigabe wird widerrufen. Ausstehende Übertragungen werden bei der neuen Kopplung lokal verworfen; bereits übertragener Verlauf bleibt erhalten.'
            : 'Verbindung wirklich trennen? Neue Übertragungen stoppen. Bereits übertragener Verlauf bleibt erhalten.')) return;
        loading = true;
        const previous = currentBinding;
        try {
            show(await request('Disconnect', {}));
            if (reconnect) show(await request('Pair', { user: previous.user, libraries: previous.libraries }));
        } catch { status.textContent = 'Aktion nicht bestätigt. Verbindungsstatus prüfen und erneut versuchen.'; }
        finally { loading = false; optionsLoaded = false; void refresh(); }
    }
    view.querySelector('#comoDisconnect').addEventListener('click', () => void disconnect(false));
    view.querySelector('#comoReconnect').addEventListener('click', () => void disconnect(true));
    addressForm.addEventListener('submit', async event => {
        event.preventDefault();
        addressStatus.textContent = '';
        try { show(await request('Address', { url: addressInput.value })); addressStatus.textContent = 'Adresse gespeichert. COMO übernimmt sie in wenigen Sekunden.'; }
        catch { addressStatus.textContent = 'Adresse ungültig. Beispiel: http://192.168.178.10:8096'; }
    });
    optionsForm.addEventListener('submit', async event => {
        event.preventDefault();
        if (saving) return;
        const options = Object.fromEntries(Array.from(optionsForm.querySelectorAll('input[name]'), input => [input.name, input.checked]));
        options.excludedLibraries = Array.from(view.querySelectorAll('#comoExclusions input:checked'), input => input.value);
        saving = true; saveButton.disabled = true; optionsStatus.textContent = '';
        try {
            const result = await request('Options', options);
            show(result); optionsStatus.textContent = 'Optionen gespeichert.';
        } catch { optionsStatus.textContent = 'Optionen nicht gespeichert. Verbindung und Bibliotheksrechte prüfen.'; }
        finally { saving = false; saveButton.disabled = false; }
    });
    view.addEventListener('viewshow', async () => {
        active = true; optionsLoaded = false; addressLoaded = false; button.disabled = true;
        try {
            const users = await ApiClient.getUsers();
            if (!active) return;
            user.replaceChildren();
            for (const account of users) { const option = document.createElement('option'); option.value = account.Id; option.textContent = account.Name; user.append(option); }
            const current = await request('Status');
            if (!active) return;
            const normalized = (current.user || '').replace(/-/g, '');
            const option = Array.from(user.options).find(item => item.value.replace(/-/g, '') === normalized);
            if (option) user.value = option.value;
            if (user.value) await libraries();
            if (!active) return;
            for (const input of view.querySelectorAll('#comoLibraries input')) input.checked = (current.libraries || []).some(id => id.replace(/-/g, '') === input.value.replace(/-/g, ''));
            show(current);
            clearInterval(timer); timer = setInterval(refresh, 5000);
        } catch { if (active) status.textContent = 'Nutzer oder Plugin nicht erreichbar. Bitte erneut öffnen.'; }
    });
    view.addEventListener('viewhide', () => { active = false; clearInterval(timer); });
}
