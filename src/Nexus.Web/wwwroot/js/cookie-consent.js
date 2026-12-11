// Aviso de cookies: mostra uma faixa até a pessoa escolher. "Aceitar" libera o armazenamento de
// preferência (tema). "Só essenciais" mantém apenas os cookies sem os quais o login não funciona,
// e o tema deixa de ser lembrado entre visitas. A escolha fica em localStorage ('cookie-consent').
// Arquivo externo, sem script inline, por causa da CSP (script-src 'self').
(function () {
    var KEY = 'cookie-consent';

    function read() {
        try {
            return localStorage.getItem(KEY);
        } catch (e) {
            return null;
        }
    }

    function save(value) {
        try {
            localStorage.setItem(KEY, value);
            if (value === 'essential') {
                localStorage.removeItem('theme');
            }
        } catch (e) {
            // Armazenamento bloqueado: a faixa volta na próxima página, nada além disso.
        }
    }

    window.nexusPreferenceStorageAllowed = function () {
        return read() === 'accepted';
    };

    function render() {
        if (read() || document.getElementById('cookie-consent')) {
            return;
        }
        var bar = document.createElement('div');
        bar.id = 'cookie-consent';
        bar.className = 'cookie-consent';
        bar.setAttribute('role', 'dialog');
        bar.setAttribute('aria-live', 'polite');
        bar.setAttribute('aria-label', 'Aviso de cookies');
        bar.innerHTML =
            '<p>O Nexus usa cookies essenciais para manter você conectado e proteger os formulários, ' +
            'e guarda no navegador a sua preferência de tema. Não usamos cookies de rastreamento ou publicidade. ' +
            '<a href="/privacidade#cookies">Saiba mais</a>.</p>' +
            '<div class="cookie-consent-actions">' +
            '<button type="button" class="btn btn-secondary" data-cookie-choice="essential">Só essenciais</button>' +
            '<button type="button" class="btn btn-primary" data-cookie-choice="accepted">Aceitar</button>' +
            '</div>';
        document.body.appendChild(bar);
    }

    document.addEventListener('click', function (e) {
        var button = e.target.closest('[data-cookie-choice]');
        if (!button) {
            return;
        }
        save(button.getAttribute('data-cookie-choice'));
        var bar = document.getElementById('cookie-consent');
        if (bar) {
            bar.remove();
        }
    });

    // A navegação aprimorada do Blazor refaz o <body>: o lib.module.js chama de novo depois dela.
    window.nexusRenderCookieConsent = render;

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', render);
    } else {
        render();
    }
})();
