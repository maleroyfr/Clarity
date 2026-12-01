// Read-only local browser checks. Requires Node 22+ and an installed Chromium browser.
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');

const [base = 'http://127.0.0.1:5081', projectId, captures, focus] = process.argv.slice(2);
assert(!focus || ['dialogs', 'deletion', 'scenarios'].includes(focus), 'Focused checks: dialogs, deletion, scenarios.');
const origin = new URL(base);
assert(origin.hostname === '127.0.0.1' && origin.protocol === 'http:', 'Use the loopback Development preview only.');
assert(/^[0-9a-f-]{36}$/i.test(projectId ?? ''), 'Pass an authorized synthetic project ID.');
const browser = process.env.CLARITY_TEST_BROWSER ?? [
  path.join(process.env['ProgramFiles(x86)'] ?? '', 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
  '/usr/bin/google-chrome', '/usr/bin/chromium'
].find(p => fs.existsSync(p));
assert(browser, 'Set CLARITY_TEST_BROWSER to an existing Chromium executable.');
if (captures) fs.mkdirSync(captures, { recursive: true });
const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'clarity-ui-smoke-'));
const child = spawn(browser, ['--headless=new', '--remote-debugging-pipe', '--disable-background-networking',
  '--no-first-run', `--user-data-dir=${profile}`, 'about:blank'], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
let session, sequence = 0, buffered = Buffer.alloc(0);
const pending = new Map();
child.stdio[4].on('data', chunk => {
  buffered = Buffer.concat([buffered, chunk]);
  for (let index; (index = buffered.indexOf(0)) >= 0;) {
    const message = JSON.parse(buffered.subarray(0, index));
    buffered = buffered.subarray(index + 1);
    if (pending.has(message.id)) { pending.get(message.id)(message); pending.delete(message.id); }
  }
});
function call(method, params = {}, target = session) {
  return new Promise((resolve, reject) => {
    const id = ++sequence;
    const timer = setTimeout(() => { pending.delete(id); reject(new Error(`CDP timeout: ${method}`)); }, 15000);
    pending.set(id, message => {
      clearTimeout(timer);
      message.error ? reject(new Error(message.error.message)) : resolve(message.result);
    });
    child.stdio[3].write(JSON.stringify({ id, method, params, sessionId: target || undefined }) + '\0');
  });
}
async function evaluate(expression) {
  const result = await call('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? result.exceptionDetails.text);
  return result.result.value;
}
async function until(expression) {
  for (let attempt = 0; attempt < 100; attempt++) {
    if (await evaluate(expression)) return;
    await wait(100);
  }
  throw new Error(`Page not ready: ${expression}`);
}
async function key(name) {
  for (const type of ['keyDown', 'keyUp']) await call('Input.dispatchKeyEvent', {
    type, key: name, code: name, windowsVirtualKeyCode: { Tab: 9, Enter: 13, Escape: 27 }[name],
    text: type === 'keyDown' && name === 'Enter' ? '\r' : undefined
  });
  await wait(100);
}
async function activate(selector) {
  await evaluate(`(() => {
    const element=document.querySelector(${JSON.stringify(selector)});
    if(!element) throw new Error('Missing action: '+${JSON.stringify(selector)});
    (element.shadowRoot?.querySelector('button,a') ?? element).focus();
  })()`);
  await key('Enter');
}
const popup = `[...document.querySelectorAll('fluent-dialog,fluent-drawer')].find(e=>{
  return e.shadowRoot?.querySelector('dialog[open]');
})`;
async function checkDialog(kind, width, theme) {
  const wizard = kind === 'client';
  await activate(`main [href*="new=${kind}"]`);
  await until(`!!(${popup})`);
  await wait(400);
  if (wizard) {
    await until("!!document.querySelector('#onboarding-name')");
    await evaluate(`(() => {
      const field=document.querySelector('#onboarding-name');
      const input=field.matches('fluent-text-input') ? field : field.querySelector('fluent-text-input');
      if(!input) throw new Error('Missing wizard input');
      (input.shadowRoot?.querySelector('input') ?? input).focus();
    })()`);
    await call('Input.insertText', { text: 'Synthetic preview only' });
    await key('Tab');
    await activate('#onboarding-next');
    await until("!!document.querySelector('#creator-access')");
    await activate('#onboarding-next');
    await until("!!document.querySelector('#onboarding-finish')");
  }
  await checkDialogBounds(kind, width, theme);
  if (wizard) {
    await activate('#onboarding-back');
    await until("!!document.querySelector('#creator-access')");
  }
  await key('Escape');
  await until(`!(${popup}) && !new URL(location.href).searchParams.has('new')`);
  const restored = await evaluate("({tag:document.activeElement?.localName,inside:!!document.activeElement?.closest('fluent-dialog,fluent-drawer')})");
  assert(!restored.inside, 'Focus remained in a dismissed dialog');
  console.log(JSON.stringify({ dialog: kind, width, theme, restored, saved: false }));
}

async function checkDialogBounds(kind, width, theme) {
  const dimensions = await evaluate(`(() => {
    const element=${popup}, dialog=element.shadowRoot.querySelector('dialog[open]'), box=dialog.getBoundingClientRect(), style=getComputedStyle(dialog);
    return {left:box.left,right:box.right,width:innerWidth,clientWidth:document.documentElement.clientWidth,scrollWidth:document.documentElement.scrollWidth,
      dialogWidth:style.width,minWidth:style.minWidth,maxWidth:style.maxWidth,drawerWidth:style.getPropertyValue('--drawer-width'),inline:dialog.getAttribute('style')};
  })()`);
  console.log(JSON.stringify({dialog:kind,dimensions}));
  assert(dimensions.left >= -1 && dimensions.right <= width + 1, `${kind} dialog exceeds viewport`);
  assert(dimensions.right - dimensions.left <= 593, `${kind} dialog ignores the native medium width`);
  assert(dimensions.scrollWidth <= dimensions.clientWidth, `${kind} dialog causes horizontal overflow`);
  if (captures) {
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    fs.writeFileSync(path.join(captures, `dialog-${kind}-${width}-${theme}.png`), Buffer.from(data, 'base64'));
  }
}

async function checkDeletion(project, width, theme) {
  const row = `document.querySelector('main tbody fluent-link[href="/projects/${project.id}"]').closest('tr')`;
  await evaluate(`(() => {
    const trigger=${row}.querySelector('fluent-menu fluent-button');
    (trigger.shadowRoot?.querySelector('button') ?? trigger).focus();
  })()`);
  await key('Enter');
  await until("!!document.querySelector('main tbody fluent-menu-list:popover-open')");
  await evaluate(`(() => {
    const item=[...${row}.querySelectorAll('fluent-menu-item')].find(e=>e.textContent.trim()==='Supprimer');
    if(!item) throw new Error('Deletion action is not discoverable');
    item.focus();
  })()`);
  await key('Enter');
  await until(`!!(${popup})`);
  await wait(300);
  await checkDialogBounds('deletion', width, theme);
  if (project.status === 0) {
    assert(await evaluate(`(${popup}).textContent.includes('Archivez d’abord ce dossier.')`), 'Active project has no archive-first guidance');
    assert(!await evaluate(`!!(${popup}).querySelector('form')`), 'Active project offers premature deletion confirmation');
  } else {
    assert(await evaluate(`(${popup}).textContent.includes('Suppression indisponible.') || !!(${popup}).querySelector('form')`),
      'Archived project has neither a storage blocker nor exact-name confirmation');
  }
  await key('Escape');
  await until(`!(${popup})`);
  const restored = await evaluate("({tag:document.activeElement?.localName,inside:!!document.activeElement?.closest('fluent-dialog,fluent-drawer')})");
  assert(!restored.inside, 'Focus remained in a dismissed deletion dialog');
  console.log(JSON.stringify({dialog:'deletion',width,theme,restored,saved:false}));
}

async function checkContextHelp(label, width, theme) {
  const onHelp = `(() => {
    let active=document.activeElement;
    while(active?.shadowRoot?.activeElement) active=active.shadowRoot.activeElement;
    while(active) {
      if(active.closest('.fluent-label-info')?.textContent.includes('Rechercher par nom ou identifiant')) return true;
      active=active.getRootNode()?.host;
    }
    return false;
  })()`;
  let reached = false;
  for (let tab = 0; tab < 100 && !reached; tab++) {
    await key('Tab');
    reached = await evaluate(onHelp);
  }
  assert(reached, `Tab cannot reach contextual help: ${label}`);
  await key('Enter');
  await until("!!document.querySelector('main fluent-popover-b[opened=true]')");
  assert(await evaluate("document.querySelector('main fluent-popover-b[opened=true]').textContent.includes('Début de nom, UPN, adresse SMTP, URL ou identifiant.')"),
    `Search guidance is missing from contextual help: ${label}`);
  if (captures && width !== 390) {
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    fs.writeFileSync(path.join(captures, `help-${width}-${theme}.png`), Buffer.from(data, 'base64'));
  }
  await key('Escape');
  await until("!document.querySelector('main fluent-popover-b[opened=true]')");
  assert(await evaluate(onHelp), `Contextual help did not return focus: ${label}`);
}

async function checkDiscoveryCollector(label) {
  const dropdown = "document.querySelector('button[aria-label=\"Collecteur\"]')?.closest('fluent-dropdown')";
  if (!await evaluate(`!!(${dropdown})?.querySelector('fluent-option[value="clarity.graph.applicationsSso"]')`)) return;
  await evaluate(`(() => {
    const select=${dropdown};
    select.click();
    select.querySelector('fluent-option[value="clarity.graph.applicationsSso"]').click();
  })()`);
  await until("document.querySelector('#Collections-panel:not([hidden])')?.innerText.includes('Connexions observées des applications')");
  assert.equal(await evaluate(`(${dropdown}).value`), 'clarity.graph.applicationsSso', `Collector did not change: ${label}`);
  assert(await evaluate("document.querySelector('#Collections-panel').getBoundingClientRect().height>0"),
    `Application collection panel is hidden: ${label}`);
  await evaluate("document.querySelector('fluent-tab[id=\"Coverage\"]').focus()");
  await key('Enter');
  await until("document.querySelector('#Coverage-panel:not([hidden])')?.innerText.includes('Couverture')");
  await evaluate("document.querySelector('fluent-tab[id=\"Collections\"]').focus()");
  await key('Enter');
  await until("document.querySelector('#Collections-panel:not([hidden])')?.innerText.includes('Connexions observées des applications')");
}

const measure = `(() => {
  const main = document.querySelector('main');
  const visible = e => { const r=e.getBoundingClientRect(); return r.width>0&&r.height>0; };
  const cells = [...main.querySelectorAll('tbody td')].filter(e=>visible(e)&&!e.closest('tr[row-state]'));
  const clipped = cells.flatMap(cell => {
    const box=cell.getBoundingClientRect();
    return [...cell.querySelectorAll('fluent-button,fluent-link,fluent-checkbox,fluent-anchor')]
      .filter(e=>visible(e)&&!e.closest('fluent-menu-list')).filter(e=>{
        const r=e.getBoundingClientRect();return r.top<box.top-1||r.bottom>box.bottom+1||r.right>box.right+1;
      }).map(e=>e.localName);
  });
  const controls = [...main.querySelectorAll('fluent-text-input,fluent-select,fluent-textarea')].filter(visible);
  const unnamed = controls.filter(e=>!e.getAttribute('aria-label')&&!e.getAttribute('label')&&!e.querySelector('[slot=label]')).map(e=>e.localName);
  return {
    title:document.title, url:location.pathname+location.search, width:innerWidth, clientWidth:document.documentElement.clientWidth,
    documentWidth:document.documentElement.scrollWidth,
    focus:document.activeElement?.localName, focusOutline:getComputedStyle(document.activeElement).outlineStyle,
    grids:main.querySelectorAll('.fluent-data-grid').length, cells:cells.length,
    firstColumnWidth:cells[0]?.getBoundingClientRect().width ?? 0,
    invalidTabs:[...main.querySelectorAll('fluent-tablist')].filter(e=>
      ![...e.querySelectorAll('fluent-tab')].some(tab=>tab.id===e.getAttribute('activeid'))).length,
    hiddenActivePanels:[...main.querySelectorAll('fluent-tablist')].filter(e=>{
      const panel=document.getElementById(e.getAttribute('activeid')+'-panel');
      return !panel || !visible(panel);
    }).length,
    misaligned:cells.filter(e=>!e.hasAttribute('multiline')&&getComputedStyle(e).alignContent!=='center').length,
    clipped, unnamed, dashes:main.innerText.includes('\\u2014'),
    errors:main.querySelectorAll('tbody [intent=error]').length,
    disconnected:getComputedStyle(document.querySelector('#blazor-error-ui')).display!=='none'
  };
})()`;

(async () => {
  const targets = await call('Target.getTargets');
  ({ sessionId: session } = await call('Target.attachToTarget', { targetId: targets.targetInfos.find(t => t.type === 'page').targetId, flatten: true }));
  await call('Page.enable');
  await call('Network.enable');
  const project = await fetch(`${origin.origin}/api/projects/${projectId}`, { headers: { 'X-Clarity-Persona': 'manager' } });
  assert(project.ok, 'The manager must be an explicit member of the synthetic project.');
  const projectData = await project.json();
  const workspace = projectData.workspaceId;
  const routes = [
    '/', '/clients', `/clients/${workspace}/projects`,
    ...['overview', 'discovery', 'discovery?view=Collections', 'discovery?view=Coverage', 'inventory',
      'inventory?view=Mappings', 'inventory?view=PendingLinks', 'scope', 'scope?view=import', 'scope?view=decisions',
      'scope?view=dependencies', 'scope?view=review', 'comparison', 'comparison?view=target', 'exports']
      .map(section => `/projects/${projectId}/${section}`)
  ];
  let checked = 0;
  const auditOnly = [3, 'AuditOnly'].includes(projectData.scenario);
  const personas = focus === 'deletion' ? ['manager'] : focus === 'scenarios' ? ['manager', 'reader']
    : focus ? ['platform-admin', 'manager'] : ['manager', 'reader', 'consultant', 'platform-admin'];
  for (const persona of personas) {
    await call('Network.setCookie', { name: 'Clarity.Persona', value: persona, url: origin.origin });
    const selected = focus === 'deletion' ? [routes[2]]
      : focus === 'scenarios' ? [routes[2], routes[4], routes[6], routes[7],
        ...(auditOnly ? [] : [`/projects/${projectId}/inventory?side=Target`])]
      : focus ? [routes[persona === 'manager' ? 2 : 1]] : routes;
    for (const [width, theme] of [[1460, 'light'], [1460, 'dark'], [390, 'light'], [390, 'dark'], [375, 'light'], [375, 'dark']]) {
      await call('Emulation.setDeviceMetricsOverride', { width, height: 850, deviceScaleFactor: 1, mobile: false });
      await call('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: theme }] });
      for (const route of selected) {
        const index = routes.indexOf(route);
        const previousDocument = await evaluate('performance.timeOrigin');
        await call('Page.navigate', { url: origin.origin + route });
        await until(`performance.timeOrigin !== ${previousDocument} && document.readyState === 'complete'`);
        const denied = persona === 'platform-admin' && index >= 3;
        await until(`(document.querySelector('main h1') || (${denied} && document.querySelector('main fluent-message-bar[intent=error]'))) && customElements.get('fluent-button') && document.fonts.status==='loaded'`);
        await wait(650);
        if (denied) {
          assert(await evaluate("document.querySelector('main fluent-message-bar[intent=error]')?.textContent.includes(\"Vous n'avez pas accès\")"),
            `Platform administration unexpectedly grants project access: ${persona} ${route}`);
          assert(!await evaluate("!!document.querySelector('main fluent-data-grid')"), `Denied project exposed a grid: ${route}`);
          checked++;
          continue;
        }
        await until("!document.querySelector('main tr[row-state=loading-content]')");
        const result = await evaluate(measure);
        const label = `${persona} ${width} ${theme} ${route}`;
        console.log(JSON.stringify({ page: label, ...result }));
        assert.equal(result.url, route, `Unexpected navigation: ${label}`);
        assert(result.documentWidth <= result.clientWidth, `Viewport overflow: ${label}`);
        assert.equal(result.invalidTabs, 0, `Tab selection hides all content: ${label}`);
        assert.equal(result.hiddenActivePanels, 0, `Selected tab content is not visible: ${label}`);
        assert.equal(result.misaligned, 0, `Non-native alignment: ${label}`);
        assert.equal(result.clipped.length, 0, `Clipped interactive grid controls: ${label}`);
        assert.equal(result.errors, 0, `Grid error state: ${label}`);
        assert(!result.disconnected && !result.dashes, `Disconnected UI or em dash: ${label}`);
        if (index === 1 && result.cells) assert(result.firstColumnWidth >= 160, `Client names are compressed: ${label}`);
        if (captures && persona === 'manager' && width !== 390 && [0, 1, 2, 3, 4, 5, 6, 7, 10].includes(index)) {
          const { data } = await call('Page.captureScreenshot', { format: 'png' });
          fs.writeFileSync(path.join(captures, `ui-${index}-${width}-${theme}.png`), Buffer.from(data, 'base64'));
        }
        if (index === 2) {
          const button = "document.querySelector('tbody fluent-menu fluent-button')";
          if (await evaluate(`!!${button}`)) {
            let reached = false;
            for (let tab = 0; tab < 100 && !reached; tab++) {
              await key('Tab');
              reached = await evaluate(`(() => {
                let active=document.activeElement;
                while(active?.shadowRoot?.activeElement) active=active.shadowRoot.activeElement;
                while(active) {
                  if(active.localName==='fluent-button' && active.closest('tbody fluent-menu')) return true;
                  active=active.getRootNode()?.host;
                }
                return false;
              })()`);
            }
            assert(reached, `Tab cannot reach row actions: ${label}`);
            await key('Enter');
            await until("!!document.querySelector('tbody fluent-menu-list:popover-open')");
            await key('Escape');
            assert(!await evaluate("!!document.querySelector('tbody fluent-menu-list:popover-open')"));
          }
        }
        if (persona === 'manager' && index === 2 && focus === 'deletion') await checkDeletion(projectData, width, theme);
        if (width !== 390 && persona === 'manager' && index === 2 && focus !== 'deletion') await checkDialog('project', width, theme);
        if (width !== 390 && persona === 'platform-admin' && index === 1) await checkDialog('client', width, theme);
        if (index === 5 && persona !== 'platform-admin') await checkDiscoveryCollector(label);
        if (persona === 'manager' && index === 7) await checkContextHelp(label, width, theme);
        checked++;
      }
    }
  }
  console.log(`PASS ${checked} role/viewport/theme pages; no submitted forms or business mutations.`);
})().catch(async error => {
  console.error(error);
  console.error(JSON.stringify(await evaluate(`(() => {
    let active=document.activeElement; while(active?.shadowRoot?.activeElement) active=active.shadowRoot.activeElement;
    return {url:location.pathname+location.search,focus:active?.localName,focusId:active?.id,
      dialogs:[...document.querySelectorAll('fluent-dialog,fluent-drawer')].map(e=>({
        tag:e.localName,attributes:[...e.attributes].map(a=>[a.name,a.value]),display:getComputedStyle(e).display,rect:e.getBoundingClientRect().toJSON(),
        open:!!e.shadowRoot?.querySelector('dialog[open]')
      }))};
  })()`)));
  if (captures) {
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    fs.writeFileSync(path.join(captures, 'ui-failure.png'), Buffer.from(data, 'base64'));
  }
  process.exitCode = 1;
}).finally(async () => {
  try { await call('Browser.close', {}, null); } catch (error) { console.error('Browser cleanup:', error.message); }
  if (child.exitCode === null) await Promise.race([new Promise(resolve => child.once('exit', resolve)), wait(2000)]);
  if (child.exitCode === null) child.kill();
  fs.rmSync(profile, { recursive: true, maxRetries: 5, retryDelay: 200 });
});
