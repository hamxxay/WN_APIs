// CMB_71 scouting pass: opens each staff-site screen of the combined invoice, saves a screenshot and the page text.
// usage: node scout.mjs <work folder>   (the folder with session.json from "serve")
import { createRequire } from 'module';
const require = createRequire(import.meta.url);
const { chromium } = require('E:/DigitalInvoice500-frontend/node_modules/playwright');
const fs = require('fs');

const work = process.argv[2];
const s = JSON.parse(fs.readFileSync(`${work}/session.json`, 'utf8'));
const out = `${work}/scout`;
fs.mkdirSync(out, { recursive: true });
const log = [];

const browser = await chromium.launch();
const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
await ctx.addInitScript(([t, u]) => {
  if (location.origin === 'http://localhost:4200' && !localStorage.getItem('wn_token')) {
    localStorage.setItem('wn_token', t);
    localStorage.setItem('wn_user', u);
  }
}, [s.token, JSON.stringify(s.user)]);
const page = await ctx.newPage();
page.on('console', m => { if (m.type() === 'error') log.push(`console error: ${m.text().slice(0, 300)}`); });
page.on('response', r => { if (r.url().includes(':5200/') && r.status() >= 400) log.push(`api ${r.status()} ${r.request().method()} ${r.url().replace('http://localhost:5200', '')}`); });

async function visit(name, path) {
  log.push(`== ${name} ${path}`);
  try {
    await page.goto(`http://localhost:4200${path}`, { waitUntil: 'networkidle', timeout: 60000 });
  } catch (e) { log.push(`goto: ${e.message.split('\n')[0]}`); }
  await page.waitForTimeout(1500);
  log.push(`url now: ${page.url()}`);
  await page.screenshot({ path: `${out}/${name}.png`, fullPage: false });
  fs.writeFileSync(`${out}/${name}.txt`, await page.locator('body').innerText().catch(() => ''));
}

await visit('01-billing-settings', '/admin/billing-settings');
await visit('02-invoice-approvals', '/admin/invoice-approvals');
await visit('03-invoices', '/admin/invoices');
await visit('04-fee-receipts', '/admin/fee-receipts');
await visit('05-customers', '/admin/customers');
await visit('06-bookings', '/admin/bookings');

fs.writeFileSync(`${out}/log.txt`, log.join('\n'));
await browser.close();
console.log(log.join('\n'));
