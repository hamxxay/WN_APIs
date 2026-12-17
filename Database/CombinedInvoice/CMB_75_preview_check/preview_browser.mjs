// CMB_75 browser check: the Combined Invoices Preview page, in Chromium, against CMB_71's test host (Phase 5 data on a copy of SAC400).
// usage: node preview_browser.mjs <CMB_71 work folder>   (CMB_71 "serve" running on :5200, the staff site on :4200)
// Signs in as super admin user 2 with the host's token. Turns the switch off and on again (the host restores SAC400 at the end).
// Writes <work>/preview/NN-name.png. Prints booking numbers and test customer codes only.
import { createRequire } from 'module';
const require = createRequire(import.meta.url);
const { chromium } = require('E:/DigitalInvoice500-frontend/node_modules/playwright');
const fs = require('fs');

const work = process.argv[2];
const s = JSON.parse(fs.readFileSync(`${work}/session.json`, 'utf8'));
const ids = s.ids;
const out = `${work}/preview`;
fs.mkdirSync(out, { recursive: true });
const SITE = 'http://localhost:4200', API = 'http://localhost:5200/api';
let pass = 0, fail = 0, shot = 0;
const apiErrors = [];

const browser = await chromium.launch();
const ctx = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
await ctx.addInitScript(([t, u]) => {
  if (location.origin === 'http://localhost:4200' && !localStorage.getItem('wn_token')) {
    localStorage.setItem('wn_token', t);
    localStorage.setItem('wn_user', u);
  }
}, [s.token, JSON.stringify(s.user)]);
const page = await ctx.newPage();
page.on('response', r => {
  if (r.url().includes(':5200/') && r.status() >= 400) apiErrors.push(`${r.status()} ${r.request().method()} ${r.url().replace('http://localhost:5200', '')}`);
});

function check(name, ok, detail = '') {
  ok ? pass++ : fail++;
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? '  [' + detail + ']' : ''}`);
}
async function snap(name, full = false) {
  shot++;
  await page.screenshot({ path: `${out}/${String(shot).padStart(2, '0')}-${name}.png`, fullPage: full });
}
const text = async (loc) => (await loc.innerText().catch(() => '')).replace(/\s+/g, ' ');
const body = () => text(page.locator('body'));
const rowOf = (code) => page.locator('tbody tr', { hasText: code });
async function setMonth(v) {
  await page.locator('#cip-month').fill(v);
  await page.locator('#cip-month').dispatchEvent('change');
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.waitForTimeout(800);
}
async function setSwitch(enabled) {
  const r = await page.request.put(`${API}/admin/billing-settings/combine-invoices`, { headers: { Authorization: `Bearer ${s.token}` }, data: { enabled } });
  return r.status();
}
const A = `#${ids.a1} + #${ids.a2} + #${ids.a3} + #${ids.a4}`;

try {
  // 1. The menu entry opens the page.
  await page.goto(`${SITE}/admin/billing-settings`, { waitUntil: 'networkidle', timeout: 60000 }).catch(() => {});
  await page.waitForTimeout(1200);
  const link = page.getByRole('link', { name: 'Combined Invoices Preview' });
  check('menu: "Combined Invoices Preview" is in the side menu', await link.count() > 0);
  if (await link.count() > 0) { await link.first().click(); await page.waitForLoadState('networkidle').catch(() => {}); await page.waitForTimeout(1200); }
  check('menu: the link opens /admin/combined-invoice-preview', page.url().endsWith('/admin/combined-invoice-preview'), page.url());

  // 2. Default month: January 2027, already billed by the host's billing job, so the pairs show from February.
  let t = await body();
  check('default month is next month (January 2027)', await page.locator('#cip-month').inputValue() === '2027-01' && t.includes('January 2027'));
  check('January: summary "0 customers get 0 combined invoices (0 bookings) · 6 combine later · 4 stay separate"',
    t.includes('0 customers get 0 combined invoices (0 bookings)') && t.includes('6 combine later') && t.includes('4 stay separate'));
  check('switch on: no "switched off" banner', !t.includes('Combined invoices are switched off'));
  const aJan = await text(rowOf('WN00188').first());
  check('January: customer A is "Later", "From February 2027"', aJan.includes('Later') && aJan.includes('From February 2027'));
  await snap('january', true);

  // 3. February: A (two locations), B, C and E combined; D kept separate; A's 3-monthly, WHT and receivable bookings with reasons.
  await setMonth('2027-02');
  t = await body();
  check('February: heading and summary "5 customers get 5 combined invoices (12 bookings) · 1 combine later · 4 stay separate"',
    t.includes('February 2027') && t.includes('5 customers get 5 combined invoices (12 bookings)') && t.includes('1 combine later') && t.includes('4 stay separate'));
  const aRows = rowOf('WN00188');
  check('February: customer A has two rows (two locations)', await aRows.count() === 2);
  const a1 = await text(aRows.first());
  check(`February: A's first row "Combined", "One invoice: ${A}"`, a1.includes('Combined') && a1.includes(`One invoice: ${A}`));
  check(`February: #${ids.a6} (every 3 months) shows its reason`, a1.includes('is billed every month, and this booking every 3 months'));
  check(`February: #${ids.a7} (withholding tax) shows its reason`, a1.includes('different withholding tax setting'));
  check(`February: #${ids.a8} (receivable) shows its reason`, a1.includes('different receivable account'));
  check(`February: each left-out booking has one sentence, against a combined booking ("Booking #${ids.a1} is billed every month, and this booking every 3 months.")`,
    a1.includes(`Booking #${ids.a1} is billed every month, and this booking every 3 months.`) && !a1.includes("more of the customer's bookings"));
  const a2 = await text(aRows.nth(1));
  check(`February: A's second location "One invoice: #${ids.a5} + #${ids.a5b}"`, a2.includes(`One invoice: #${ids.a5} + #${ids.a5b}`));
  const e = await text(rowOf('WN00192').first());
  check(`February: E "One invoice: #${ids.e1} + #${ids.e2}"`, e.includes(`One invoice: #${ids.e1} + #${ids.e2}`));
  const d = await text(rowOf('WN00191').first());
  check('February: D "Separate", "Keeps invoices separate", with the reason', d.includes('Separate') && d.includes('Keeps invoices separate') && d.includes("The customer's invoices are kept separate."));
  const firstRow = await text(page.locator('tbody tr').first());
  check('February: combined customers are listed first', firstRow.includes('Combined'));
  await snap('february', true);

  // 4. Filters.
  await page.getByRole('button', { name: /^Separate \(4\)$/ }).click();
  await page.waitForTimeout(300);
  let rows = await page.locator('tbody tr').count();
  t = await text(page.locator('tbody'));
  check('filter "Separate (4)": 4 rows, none combined', rows === 4 && !t.includes('One invoice'), `${rows} rows`);
  await snap('filter-separate');
  await page.getByRole('button', { name: /^Combined \(5\)$/ }).click();
  await page.waitForTimeout(300);
  rows = await page.locator('tbody tr').count();
  check('filter "Combined (5)": 5 rows', rows === 5, `${rows} rows`);
  await page.getByRole('button', { name: /^All \(10\)$/ }).click();
  await page.waitForTimeout(300);
  check('filter "All (10)": 10 rows', await page.locator('tbody tr').count() === 10);

  // 5. May 2027: WN00003's four SAC400 bookings join (their next rent month is May).
  await setMonth('2027-05');
  const w3 = await text(rowOf('WN00003').first());
  check('May: WN00003 "One invoice: #592 + #598 + #844 + #845"', w3.includes('One invoice: #592 + #598 + #844 + #845'));

  // 6. A month outside the range: the API's message, shown on the page.
  const before = apiErrors.length;
  await setMonth('2020-01');
  t = await body();
  check('a past month: the page shows "Choose a month from December 2026 to December 2027."', t.includes('Choose a month from December 2026 to December 2027.'));
  await snap('past-month');
  check('a past month: the API answered 400', apiErrors.slice(before).some(x => x.startsWith('400 GET /api/admin/combined-invoices/preview')));
  apiErrors.splice(before);

  // 7. The switch off: the banner, and the same answer (the preview takes the switch as on).
  check('switch turned off through the API', await setSwitch(false) === 200);
  await setMonth('2027-02');
  t = await body();
  check('switch off: the banner "Combined invoices are switched off. This shows what billing would do in February 2027 if they were on"',
    t.includes('Combined invoices are switched off.') && t.includes('This shows what billing would do in February 2027 if they were on'));
  check('switch off: still "5 customers get 5 combined invoices"', t.includes('5 customers get 5 combined invoices (12 bookings)'));
  await snap('switch-off');
  check('switch turned on again', await setSwitch(true) === 200);

  // 8. Not signed in: the API refuses.
  const anon = await page.request.get(`${API}/admin/combined-invoices/preview`, { headers: { Authorization: '' } });
  check('without a token the API answers 401', anon.status() === 401, String(anon.status()));
} catch (e) {
  check('ran without error', false, e.message.split('\n')[0].slice(0, 200));
  await snap('error', true);
}

check('no other API call answered an error', apiErrors.filter(x => !x.includes('/combined-invoices/preview') || !x.startsWith('401')).length === 0, apiErrors.join('; '));
await browser.close();
console.log(fail === 0 ? `ALL PASS ${pass}/${pass}` : `FAILED ${fail} of ${pass + fail}`);
process.exit(fail === 0 ? 0 : 1);
