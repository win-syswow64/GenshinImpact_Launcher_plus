// Browser regression for the static website. No game or user data accessed.
const { chromium } = require('../../artifacts/website-tests/node_modules/playwright');
const AxeBuilder = require('../../artifacts/website-tests/node_modules/@axe-core/playwright').default;
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const root = path.resolve(__dirname, '..');
const output = path.resolve(__dirname, '../../artifacts/website-tests/results');
const results = [];
const types = {'.html':'text/html; charset=utf-8','.css':'text/css; charset=utf-8','.js':'text/javascript; charset=utf-8','.png':'image/png','.svg':'image/svg+xml','.json':'application/json; charset=utf-8'};
const server = http.createServer((request, response) => {
  let pathname = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
  if (pathname.startsWith('/project/')) pathname = pathname.slice('/project'.length);
  if (pathname.endsWith('/')) pathname += 'index.html';
  const file = path.resolve(root, '.' + pathname);
  if (!file.startsWith(root + path.sep)) { response.writeHead(403); response.end(); return; }
  fs.readFile(file, (error, data) => {
    if (error) { response.writeHead(404); response.end('Not found'); return; }
    response.writeHead(200, {'Content-Type':types[path.extname(file)] || 'application/octet-stream'});
    response.end(data);
  });
});
async function check(name, test) {
  try { await test(); results.push({name, passed:true}); }
  catch (error) { results.push({name, passed:false, error:error.message}); }
}
async function loadImages(page) {
  await page.evaluate(async () => {
    const images = [...document.images];
    images.forEach(image => { image.loading = 'eager'; });
    await Promise.all(images.map(image => image.decode()));
  });
}
(async () => {
  fs.mkdirSync(output, {recursive:true});
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const origin = `http://127.0.0.1:${server.address().port}`;
  let browser;
  try {
    browser = await chromium.launch({channel:'msedge', headless:true});
    const context = await browser.newContext({permissions:['clipboard-read','clipboard-write'], reducedMotion:'reduce'});
    const page = await context.newPage();
    const errors = [], badResponses = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('response', response => { if (response.url().startsWith(origin) && response.status() >= 400) badResponses.push(response.url()); });
    await page.goto(origin, {waitUntil:'networkidle'});
    await loadImages(page);
    await check('WCAG 2.1 AA homepage', async () => {
      const audit = await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21a','wcag21aa']).analyze();
      fs.writeFileSync(path.join(output, 'accessibility-home.json'), JSON.stringify(audit.violations,null,2));
      assert.deepEqual(audit.violations.map(v => ({id:v.id, nodes:v.nodes.map(n => n.target)})), []);
    });
    for (const width of [1440, 1024, 768, 390, 320]) {
      await check(`Layout and images at ${width}px`, async () => {
        await page.setViewportSize({width, height:900});
        const overflow = await page.evaluate(() => ({width:innerWidth, scroll:document.documentElement.scrollWidth, nodes:[...document.querySelectorAll('body *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).map(e => e.tagName + '.' + e.className).slice(0,10)}));
        assert(overflow.scroll <= overflow.width, 'Horizontal overflow: ' + JSON.stringify(overflow));
        assert(await page.evaluate(() => [...document.images].every(image => image.complete && image.naturalWidth > 0)), 'Image missing');
        await page.screenshot({path:path.join(output, `home-${width}.png`), fullPage:true});
      });
    }
    await page.setViewportSize({width:1440, height:1000});
    for (const name of ['home','gacha','time']) {
      await check(`Preview tab ${name}`, async () => {
        await page.locator(`#tab-${name}`).click();
        await page.waitForFunction(() => document.querySelector('#preview-image').complete && document.querySelector('#preview-image').naturalWidth > 0);
        assert.equal(await page.locator(`#tab-${name}`).getAttribute('aria-selected'), 'true');
        assert.equal(await page.locator('#preview-panel').getAttribute('aria-labelledby'), `tab-${name}`);
        assert((await page.locator('#preview-image').getAttribute('src')).endsWith(`${name}.png`));
      });
    }
    await check('Preview keyboard navigation', async () => {
      await page.locator('#tab-time').focus(); await page.keyboard.press('ArrowRight');
      assert.equal(await page.locator('#tab-home').getAttribute('aria-selected'), 'true');
      await page.keyboard.press('End'); assert.equal(await page.locator('#tab-time').getAttribute('aria-selected'), 'true');
      await page.keyboard.press('Home'); assert.equal(await page.locator('#tab-home').getAttribute('aria-selected'), 'true');
    });
    await check('Zoom dialog, Escape and focus restoration', async () => {
      await page.locator('.zoom-button').click();
      assert(await page.locator('#image-dialog').evaluate(element => element.open));
      assert.equal(await page.locator('#dialog-title').textContent(), '游戏概览');
      await page.keyboard.press('Escape');
      assert(!(await page.locator('#image-dialog').evaluate(element => element.open)));
      assert(await page.locator('.zoom-button').evaluate(element => document.activeElement === element));
      assert(!(await page.locator('body').evaluate(element => element.classList.contains('dialog-open'))));
    });
    await check('Zoom close button', async () => {
      await page.locator('.zoom-button').click(); await page.locator('#close-dialog').click();
      assert(!(await page.locator('#image-dialog').evaluate(element => element.open)));
    });
    await check('FAQ expansion', async () => {
      const first = page.locator('details').first(); await first.locator('summary').click();
      assert(await first.evaluate(element => element.open)); await first.locator('summary').click();
      assert(!(await first.evaluate(element => element.open)));
    });
    await check('Clipboard command', async () => {
      await page.locator('#copy-clone').click();
      await page.waitForFunction(() => document.querySelector('#copy-status').textContent === '克隆命令已复制');
      assert.equal(await page.evaluate(() => navigator.clipboard.readText()), 'git clone https://github.com/win-syswow64/GenshinImpact_Launcher_plus.git');
    });
    await check('Clipboard denial feedback', async () => {
      await page.evaluate(() => { Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{writeText:async () => {throw new Error('Denied');}}}); });
      await page.locator('#copy-clone').click();
      await page.waitForFunction(() => document.querySelector('#copy-status').textContent.includes('浏览器不允许复制'));
    });
    await check('Mobile menu and anchor navigation', async () => {
      await page.setViewportSize({width:390, height:844}); await page.goto(origin);
      await page.locator('.menu-toggle').click(); assert.equal(await page.locator('.menu-toggle').getAttribute('aria-expanded'), 'true');
      await page.locator('#navigation a[href="#features"]').click();
      assert.equal(await page.locator('.menu-toggle').getAttribute('aria-expanded'), 'false');
      assert.equal(new URL(page.url()).hash, '#features');
    });
    await check('Download destinations and external link protection', async () => {
      assert.equal(await page.locator('.download-actions a').first().getAttribute('href'), 'https://github.com/win-syswow64/GenshinImpact_Launcher_plus/releases');
      assert(await page.evaluate(() => [...document.querySelectorAll('a[target="_blank"]')].every(a => a.rel.includes('noopener') && a.rel.includes('noreferrer'))));
      assert(await page.evaluate(() => [...document.querySelectorAll('a[href^="#"]')].every(a => a.hash === '' || a.hash === '#' || document.getElementById(a.hash.slice(1)))));
    });
    await check('Public report agrees with test evidence', async () => {
      const report = await (await context.request.get(origin + '/assets/verification.json')).json();
      const evidenceRoot = path.resolve(__dirname, '../../artifacts/deep-test-20261002');
      const ui = JSON.parse(fs.readFileSync(path.join(evidenceRoot, 'runtime-ui/runtime-ui.json'), 'utf8'));
      const downloads = JSON.parse(fs.readFileSync(path.join(evidenceRoot, 'download-network/live-download.json'), 'utf8'));
      const logBytes = fs.readFileSync(path.resolve(evidenceRoot, '../deep-test-20261002.log'));
      const log = logBytes.toString(logBytes[0] === 0xff && logBytes[1] === 0xfe ? 'utf16le' : 'utf8');
      assert(log.includes('Smoke tests passed (649 checks).'));
      assert.equal(ui.filter(x => x.Passed).length, report.runtimeUi.passed);
      assert.equal(downloads.filter(x => x.Status === 'PASS').length, report.officialDownloads.passed);
      assert.equal(downloads.filter(x => x.Status === 'FAIL').length, 0);
    });
    await check('Relative assets under repository subpath', async () => {
      await page.goto(origin + '/project/', {waitUntil:'networkidle'});
      await loadImages(page);
      assert(await page.evaluate(() => [...document.images].every(image => image.complete && image.naturalWidth > 0)));
      await page.locator('#tab-gacha').click();
      await page.waitForFunction(() => document.querySelector('#preview-image').complete && document.querySelector('#preview-image').naturalWidth > 0);
      await page.locator('.quality-note a').click(); assert(new URL(page.url()).pathname.endsWith('/project/verification.html'));
      assert.equal(await page.locator('h1').textContent(), '本轮测试，覆盖了什么？');
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await page.screenshot({path:path.join(output,'report-mobile.png'),fullPage:true});
    });
    await check('WCAG 2.1 AA report', async () => {
      const audit = await new AxeBuilder({page}).withTags(['wcag2a','wcag2aa','wcag21a','wcag21aa']).analyze();
      fs.writeFileSync(path.join(output, 'accessibility-report.json'), JSON.stringify(audit.violations,null,2));
      assert.deepEqual(audit.violations.map(v => ({id:v.id, nodes:v.nodes.map(n => n.target)})), []);
    });
    await check('Site works without JavaScript', async () => {
      const noScript = await browser.newContext({javaScriptEnabled:false, viewport:{width:390,height:844}});
      const fallback = await noScript.newPage(); await fallback.goto(origin);
      assert(await fallback.locator('h1').isVisible());
      assert.equal(await fallback.locator('.download-actions a').count(), 2);
      assert(await fallback.locator('#navigation a[href="#features"]').isVisible());
      await fallback.locator('details').first().locator('summary').click();
      assert(await fallback.locator('details').first().evaluate(element => element.open));
      await noScript.close();
    });
    await check('No JavaScript errors or missing local resources', async () => { assert.deepEqual(errors, []); assert.deepEqual(badResponses, []); });
  } finally {
    if (browser) await browser.close();
    await new Promise(resolve => server.close(resolve));
    const summary = {timestamp:new Date().toISOString(), passed:results.filter(x => x.passed).length, failed:results.filter(x => !x.passed).length, results};
    fs.writeFileSync(path.join(output,'checks.json'), JSON.stringify(summary,null,2));
    console.log(JSON.stringify(summary,null,2));
    if (summary.failed) process.exitCode = 1;
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
