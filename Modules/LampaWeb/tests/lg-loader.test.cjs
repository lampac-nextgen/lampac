const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const sourceDir = path.join(__dirname, '../widgets/lg/app');
const read = name => fs.readFileSync(path.join(sourceDir, name), 'utf8').replace(/^\uFEFF/, '');

function boot(savedUrl, serverMode = 'true') {
    const storage = new Map([
        ['lampac_lg_loader_fix_v1', 'true'],
        ['lampac_is_server', serverMode],
        ['favorites', 'keep-me'],
        ['app.js', 'window.offlineAppLoaded = true;']
    ]);
    if (savedUrl) storage.set('lampac_url', savedUrl);
    const events = [];
    let remote;
    const style = {
        href: 'css/app.css',
        nextSibling: { href: 'css/stock-fonts.css' },
        parentNode: {
            insertBefore(link, next) {
                assert.equal(next, style.nextSibling);
                assert.equal(link.rel, 'stylesheet');
                assert.equal(link.id, 'lampa-server-css');
                assert.ok(!remote);
                link.parentNode = this;
                remote = link;
                events.push(['css', link.href]);
            }
        }
    };
    const scripts = [];
    const context = {
        console: { log() {} },
        localStorage: {
            getItem: key => storage.has(key) ? storage.get(key) : null,
            setItem: (key, value) => storage.set(key, String(value)),
            removeItem: key => storage.delete(key)
        },
        document: {
            getElementById(id) { return id === 'lampa-css' ? style : remote; },
            createElement(tag) {
                if (tag === 'script') return {};
                assert.equal(tag, 'link');
                return { remove() { if (remote === this) remote = null; this.parentNode = null; } };
            },
            getElementsByTagName(tag) {
                assert.equal(tag, 'body');
                return [{ appendChild(script) { scripts.push(script); events.push(['js', script.src]); } }];
            }
        },
        setInterval() { return 1; },
        clearTimeout() {}
    };
    context.window = context;
    vm.createContext(context);
    vm.runInContext(read('loader.js').split('{localhost}').join('http://lampac.test:9118'), context);
    context.startAppWithDeepLink();
    return { context, storage, style, scripts, events, get remote() { return remote; } };
}

for (const savedUrl of [undefined, 'http://media.test:9118', 'https://example.test/lampa/']) {
    test(`CSS and JS use the saved server: ${savedUrl || 'package default'}`, () => {
        const { style, remote, scripts, events, storage, context } = boot(savedUrl);
        const base = (savedUrl || 'http://lampac.test:9118').replace(/\/$/, '') + '/';
        assert.equal(remote.href, base + 'css/app.css?v=' + context.cache_version);
        assert.equal(style.disabled, false);
        remote.onload();
        assert.equal(style.disabled, true);
        assert.equal(scripts[0].src, base + 'app.min.js?v' + context.cache_version);
        assert.equal(scripts[1].src, base + 'lampainit.js?v=' + context.cache_version);
        assert.equal(events[0][0], 'css');
        assert.equal(storage.get('lampac_url'), savedUrl || 'http://lampac.test:9118');
        assert.equal(storage.get('favorites'), 'keep-me');
    });
}

test('a CSS failure leaves the bundled link active without any retry', () => {
    const f = boot();
    f.remote.onerror();
    assert.equal(f.style.href, './css/app.css');
    assert.equal(f.style.disabled, false);
    assert.equal(f.remote, null);
});

test('an old response cannot disable the fallback after a server switch', () => {
    const f = boot();
    const old = f.remote;
    f.context.loadServerStyles('https://new.test');
    old.onload();
    assert.equal(f.style.disabled, false);
    assert.match(f.remote.href, /^https:\/\/new\.test\//);
    f.remote.onload();
    assert.equal(f.style.disabled, true);
    f.context.isLampac = '';
    f.context.loadServerStyles('https://new.test');
    assert.equal(f.remote, null);
    assert.equal(f.style.disabled, false);
    assert.equal(f.style.href, 'css/app.css');
});

test('Lampa widget CSS replacement cannot remove the packaged fallback in Lampac mode', () => {
    const f = boot();
    assert.notEqual(f.style.href, 'css/app.css');
    const base = 'file:///widget/index.html';
    assert.equal(new URL(f.style.href, base).href, new URL('css/app.css', base).href);
});

test('existing cached JavaScript fallback and non-Lampac mode still work', () => {
    const { scripts, context, storage } = boot('https://example.test', '');
    assert.equal(scripts.length, 1);
    assert.equal(context.document.getElementById('lampa-css').href, 'css/app.css');
    scripts[0].onerror();
    assert.equal(context.offlineAppLoaded, true);
    assert.equal(storage.get('favorites'), 'keep-me');
});

test('local welcome and fonts remain usable without server asset URLs', () => {
    const html = read('index.html');
    assert.match(html, /id="lampa-css"[^>]+href="css\/app\.css"/);
    assert.ok(html.indexOf('css/stock-fonts.css') > html.indexOf('id="lampa-css"'));
    assert.ok(html.includes("url('img/welcome.jpg')"));
    const rules = read('css/stock-fonts.css').split('@font-face').slice(1);
    assert.equal(rules.length, 4);
    for (const rule of rules) assert.ok(read('css/app.css').replace(/\r/g, '').includes('@font-face' + rule.replace(/\r/g, '').trimEnd()));
});

test('app and control versions match', () => {
    const app = JSON.parse(read('appinfo.json'));
    assert.equal(app.id, 'com.lampac.tv');
    assert.equal(read('../control/control').match(/^Version: (.+)$/m)[1], app.version);
});
