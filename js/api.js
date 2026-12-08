(function () {
    const tokenKey = 'solstice-session-token';
    const userKey = 'solstice-session-user';

    if (location.protocol !== 'file:') {
        const legacyToken = sessionStorage.getItem(tokenKey);
        const legacyUser = sessionStorage.getItem(userKey);
        if (!localStorage.getItem(tokenKey) && legacyToken) {
            localStorage.setItem(tokenKey, legacyToken);
            if (legacyUser) localStorage.setItem(userKey, legacyUser);
        }
        sessionStorage.removeItem(tokenKey);
        sessionStorage.removeItem(userKey);
    }

    function sessionToken() {
        return localStorage.getItem(tokenKey);
    }

    function clearSession() {
        localStorage.removeItem(tokenKey);
        localStorage.removeItem(userKey);
        sessionStorage.removeItem(tokenKey);
        sessionStorage.removeItem(userKey);
    }

    async function request(path, options) {
        if (location.protocol === 'file:') {
            throw new Error('This page was opened as a local file and cannot connect to the SQL database. Run start-app.bat, then open http://127.0.0.1:5080 and try again.');
        }
        const settings = options || {};
        const headers = new Headers(settings.headers || {});
        const token = sessionToken();
        if (token) headers.set('Authorization', 'Bearer ' + token);
        if (settings.body && !(settings.body instanceof FormData) && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json');
        const method = (settings.method || 'GET').toUpperCase();
        const maxAttempts = method === 'GET' ? 2 : 1;
        let response;
        for (let attempt = 1; attempt <= maxAttempts; attempt += 1) {
            try {
                response = await fetch('/api' + path, { ...settings, headers });
            } catch (cause) {
                if (attempt < maxAttempts) {
                    await new Promise((resolve) => setTimeout(resolve, 400));
                    continue;
                }
                const error = new Error('Cannot reach the Solstice server. Start it with start-app.bat, then open http://127.0.0.1:5080 and try again. Your account was not created.');
                error.cause = cause;
                throw error;
            }
            if (attempt < maxAttempts && (response.status === 502 || response.status === 503 || response.status === 504)) {
                await new Promise((resolve) => setTimeout(resolve, 400));
                continue;
            }
            break;
        }
        const text = await response.text();
        let body = null;
        if (text) {
            try {
                body = JSON.parse(text);
            } catch {
                const contentType = response.headers.get('content-type') || 'unknown content type';
                let hint = '';
                if ((response.status === 502 || response.status === 530) && location.hostname.endsWith('.trycloudflare.com')) {
                    hint = ' Your Cloudflare Tunnel cannot reach the local Solstice server or has disconnected. Restart the server and cloudflared tunnel, then open the new URL.';
                } else if (response.status === 404 && (location.hostname === '127.0.0.1' || location.hostname === 'localhost') && location.port !== '5080') {
                    hint = ' Open http://127.0.0.1:5080 instead of a static file server (port ' + (location.port || '80') + ').';
                }
                const error = new Error('The server returned a non-JSON response (HTTP ' + response.status + ', ' + contentType + ').' + hint);
                error.status = response.status;
                throw error;
            }
        }
        if (!response.ok) {
            const error = new Error(body && body.error ? body.error : 'Request failed (' + response.status + ').');
            error.status = response.status;
            throw error;
        }
        return body;
    }

    function setSession(session) {
        localStorage.setItem(tokenKey, session.token);
        localStorage.setItem(userKey, JSON.stringify(session.user));
        sessionStorage.removeItem(tokenKey);
        sessionStorage.removeItem(userKey);
    }

    async function signIn(email, password, role) {
        const session = await request('/auth/login', {
            method: 'POST',
            body: JSON.stringify({ email, password, role })
        });
        setSession(session);
        return session.user;
    }

    async function signUp(name, email, password, role) {
        const session = await request('/auth/register', {
            method: 'POST',
            body: JSON.stringify({ name, email, password, role })
        });
        setSession(session);
        return session.user;
    }

    async function currentUser() {
        const token = sessionToken();
        if (location.protocol === 'file:' || !token) return null;
        try {
            const user = await request('/auth/me');
            if (sessionToken() !== token) return null;
            localStorage.setItem(userKey, JSON.stringify(user));
            return user;
        } catch (error) {
            if (error.status === 401) {
                if (sessionToken() === token) clearSession();
                return null;
            }
            throw error;
        }
    }

    async function signOut() {
        try {
            if (sessionToken()) {
                await request('/auth/logout', { method: 'POST' });
            }
        } finally {
            clearSession();
        }
    }

    async function requireRole(role) {
        const user = await currentUser();
        if (!user || user.role !== role) {
            const returnTo = encodeURIComponent(location.pathname + location.search);
            location.href = 'Login.html?role=' + role + '&returnTo=' + returnTo;
            return null;
        }
        return user;
    }

    function showError(element, error) {
        if (!element) {
            alert(error.message || 'Something went wrong.');
            return;
        }
        element.textContent = error.message || 'Something went wrong.';
        element.hidden = false;
    }

    async function restoreAccountHeader() {
        const loginControl = document.querySelector('[data-account-login]');
        if (!loginControl || location.protocol === 'file:') return;
        try {
            const user = await currentUser();
            if (!user) return;

            const dashboard = user.role === 'artist' ? 'artist-dashboard.html' : 'collector-dashboard.html';
            loginControl.textContent = user.role === 'artist' ? 'My Studio' : 'My Account';
            loginControl.onclick = () => { location.href = dashboard; };
            loginControl.setAttribute('aria-label', 'Open ' + user.role + ' account');

            const header = loginControl.closest('.user-menu, .header-actions');
            if (!header || header.querySelector('[data-session-logout]')) return;
            const logout = document.createElement('button');
            logout.type = 'button';
            logout.className = 'header-login-btn';
            logout.dataset.sessionLogout = '';
            logout.textContent = 'Log out';
            logout.addEventListener('click', async () => {
                try {
                    await signOut();
                } catch (error) {
                    alert(error.message);
                }
                location.href = 'index.html';
            });
            header.appendChild(logout);
        } catch (error) {
            console.error('Could not restore the signed-in account:', error);
        }
    }

    window.addEventListener('DOMContentLoaded', restoreAccountHeader);

    window.Api = {
        request,
        signIn,
        signUp,
        signOut,
        currentUser,
        requireRole,
        showError
    };
})();
