/* All assets are local. No internet is needed to play. */
window.musicQuiz = (() => {
    const key = "musicquiz.session.v1";
    let connection, reference, token, stopped = false, retry, timer, syncing = false, dirty = false;
    const call = async (method, ...args) => {
        if (reference) { try { await reference.invokeMethodAsync(method, ...args); } catch { /* Blazor circuit may be reconnecting. */ } }
    };
    async function sync() {
        dirty = true;
        if (syncing || connection?.state !== signalR.HubConnectionState.Connected) return;
        syncing = true;
        try {
            while (dirty && !stopped) {
                dirty = false;
                const requestedToken = token;
                const state = await connection.invoke("GetState", requestedToken || null);
                if (token !== requestedToken) { dirty = true; continue; }
                if (token && !state.playerId) { token = null; localStorage.removeItem(key); }
                await call("ConnectionChanged", true);
                await call("ReceiveState", state);
            }
        } catch { dirty = true; } finally { syncing = false; }
    }
    async function connect() {
        if (stopped) return;
        try { await connection.start(); await call("ConnectionChanged", true); await sync(); }
        catch { await call("ConnectionChanged", false); retry = setTimeout(connect, 3000); }
    }
    let adminReference, adminConnection, adminRetry, adminStopped = true, adminSnapshot;
    let adminAudio, adminHandlers, adminOwner = false, appliedVersion = -1;
    let suppressPlay = 0, suppressPause = 0, manualPlayPending = false;
    const adminCall = async (method, ...args) => {
        if (adminReference) { try { await adminReference.invokeMethodAsync(method, ...args); } catch { /* Circuit may be reconnecting. */ } }
    };
    function pauseForState() {
        if (adminAudio && !adminAudio.paused) { suppressPause++; adminAudio.pause(); }
    }
    function detachAudio() {
        if (adminAudio && adminHandlers)
            for (const [event, handler] of Object.entries(adminHandlers)) adminAudio.removeEventListener(event, handler);
        adminAudio?.pause(); adminAudio = null; adminHandlers = null;
        suppressPlay = 0; suppressPause = 0; manualPlayPending = false;
    }
    function syncAdmin(snapshot, force = false) {
        if (adminSnapshot && snapshot.version < adminSnapshot.version) return;
        adminSnapshot = snapshot;
        const audio = document.getElementById("admin-audio");
        let rebound = false;
        if (audio !== adminAudio) {
            detachAudio(); adminAudio = audio; appliedVersion = -1; rebound = true;
            if (audio) {
                adminHandlers = {
                    play() {
                        if (suppressPlay > 0) { suppressPlay--; return; }
                        if (!adminSnapshot?.canPlay || audio.dataset.roundId !== adminSnapshot.roundId) { pauseForState(); return; }
                        adminOwner = true; manualPlayPending = true;
                    },
                    playing() {
                        if (!manualPlayPending) return;
                        manualPlayPending = false;
                        void adminCall("AudioEvent", audio.dataset.roundId, "play");
                    },
                    pause() {
                        if (suppressPause > 0) { suppressPause--; return; }
                        manualPlayPending = false;
                        if (adminSnapshot?.canPlay) void adminCall("AudioEvent", audio.dataset.roundId, "pause");
                    },
                    ended() { if (adminSnapshot?.canPlay) void adminCall("AudioEvent", audio.dataset.roundId, "pause"); },
                    error() { void adminCall("AudioError"); }
                };
                for (const [event, handler] of Object.entries(adminHandlers)) audio.addEventListener(event, handler);
            }
        }
        if (!audio) return;
        if (audio.dataset.roundId !== snapshot.roundId) { pauseForState(); return; }
        if (!rebound && !force && snapshot.version <= appliedVersion) return;
        appliedVersion = snapshot.version;
        if (!snapshot.shouldPlay) pauseForState();
        else if (adminOwner && audio.paused) {
            if (audio.ended) audio.currentTime = 0;
            suppressPlay++;
            audio.play().catch(() => { suppressPlay = Math.max(0, suppressPlay - 1); if (adminSnapshot?.shouldPlay) void adminCall("AudioError"); });
        }
    }
    async function connectAdmin() {
        if (adminStopped) return;
        try { await adminConnection.start(); syncAdmin((await adminConnection.invoke("GetAdminState")).playback, true); }
        catch { if (!adminStopped) adminRetry = setTimeout(connectAdmin, 3000); }
    }
    return {
        async startAdmin(dotnet) {
            adminReference = dotnet; adminStopped = false; adminSnapshot = null; adminOwner = false;
            adminConnection = new signalR.HubConnectionBuilder().withUrl("/hubs/game")
                .withAutomaticReconnect([0, 1000, 2000, 5000, 10000]).configureLogging(signalR.LogLevel.Warning).build();
            adminConnection.on("PlaybackChanged", syncAdmin);
            adminConnection.onreconnecting(pauseForState);
            adminConnection.onreconnected(async () => {
                try { syncAdmin((await adminConnection.invoke("GetAdminState")).playback, true); } catch { pauseForState(); }
            });
            adminConnection.onclose(() => { pauseForState(); if (!adminStopped) adminRetry = setTimeout(connectAdmin, 3000); });
            await connectAdmin();
        },
        syncAdmin,
        async stopAdmin() {
            adminStopped = true; clearTimeout(adminRetry); adminReference = null;
            detachAudio(); adminSnapshot = null; adminOwner = false; appliedVersion = -1;
            if (adminConnection) await adminConnection.stop();
        },
        async start(dotnet) {
            reference = dotnet; stopped = false;
            try { token = localStorage.getItem(key); } catch { token = null; }
            connection = new signalR.HubConnectionBuilder().withUrl("/hubs/game")
                .withAutomaticReconnect([0, 1000, 2000, 5000, 10000]).configureLogging(signalR.LogLevel.Warning).build();
            connection.on("GameStateChanged", sync);
            connection.onreconnecting(() => call("ConnectionChanged", false));
            connection.onreconnected(async () => { await call("ConnectionChanged", true); await sync(); });
            connection.onclose(async () => { await call("ConnectionChanged", false); if (!stopped) retry = setTimeout(connect, 3000); });
            timer = setInterval(sync, 10000);
            await connect();
        },
        async join(name) {
            localStorage.setItem("musicquiz.storage-test", "1"); localStorage.removeItem("musicquiz.storage-test");
            const result = await connection.invoke("Join", name, token || null);
            if (result.success) { token = result.token; localStorage.setItem(key, token); await call("ReceiveState", result.view); }
            return result;
        },
        async buzz(roundId, phase) {
            const result = await connection.invoke("Buzz", token, roundId, phase);
            if (result.success && navigator.vibrate) navigator.vibrate(35);
            await sync(); return result;
        },
        async stop() { stopped = true; clearTimeout(retry); clearInterval(timer); reference = null; if (connection) await connection.stop(); },
        confirm(message) { return window.confirm(message); },
        async play() { const audio = document.getElementById("admin-audio"); if (audio) await audio.play(); },
        pause() { document.getElementById("admin-audio")?.pause(); },
        stopAudio() { const audio = document.getElementById("admin-audio"); if (audio) { audio.pause(); audio.currentTime = 0; } }
    };
})();
