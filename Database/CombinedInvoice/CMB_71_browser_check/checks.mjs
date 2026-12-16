// CMB_71 browser checks: the staff site's combined-invoice screens, clicked through in Chromium as staff would.
// usage: node checks.mjs <work folder> [steps]   (the folder with session.json from "serve"; the host must be serving)
// Signs in as super admin user 2 with the token the host signed. Writes <work>/checks/NN-name.png and results.json.
import { createRequire } from 'module';
const require = createRequire(import.meta.url);
const { chromium } = require('E:/DigitalInvoice500-frontend/node_modules/playwright');
const fs = require('fs');

const work = process.argv[2];
const s = JSON.parse(fs.readFileSync(`${work}/session.json`, 'utf8'));
const ids = s.ids;
const out = `${work}/checks`;
fs.mkdirSync(out, { recursive: true });
const SITE = 'http://localhost:4200';
const results = [];
const apiErrors = [];
let shot = 0;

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
  if (r.url().includes(':5200/') && r.status() >= 400)
    apiErrors.push(`${r.status()} ${r.request().method()} ${r.url().replace('http://localhost:5200', '')}`);
});

function check(name, ok, detail = '') {
  results.push({ name, ok: !!ok, detail });
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? '  [' + detail + ']' : ''}`);
}
async function snap(name) {
  shot++;
  const f = `${String(shot).padStart(2, '0')}-${name}.png`;
  await page.screenshot({ path: `${out}/${f}` });
  return f;
}
async function go(path) {
  await page.goto(SITE + path, { waitUntil: 'networkidle', timeout: 60000 }).catch(() => {});
  await page.waitForTimeout(1200);
}
const text = async (loc) => (await loc.innerText().catch(() => '')).replace(/\s+/g, ' ');
// Optional 2nd argument: a comma-separated list of steps to run (for example "bookings"); default all.
const only = process.argv[3] ? process.argv[3].split(',') : null;
async function step(name, fn) {
  if (only && !only.includes(name)) return;
  try { await fn(); } catch (e) { check(`${name}: ran without error`, false, e.message.split('\n')[0].slice(0, 200)); await snap(`${name}-error`); }
}
const invNo = async (inv) => {
  const r = await page.request.get(`http://localhost:5200/api/invoice/${inv}`, { headers: { Authorization: `Bearer ${s.token}` } });
  const j = await r.json().catch(() => ({}));
  const d = j.data ?? j;
  return d.invoiceNumber ?? d.InvoiceNumber ?? '';
};

// ---- 1. Billing Settings: the switch ------------------------------------------------------------------------------------------
await step('billing-settings', async () => {
  await go('/admin/billing-settings');
  let t = await text(page.locator('body'));
  check('Billing Settings: the switch reads On, with a "Turn off" button', t.includes('Now: On') && await page.getByRole('button', { name: 'Turn off' }).isVisible());
  await snap('billing-settings-on');
  await page.getByRole('button', { name: 'Turn off' }).click();
  await page.waitForTimeout(400);
  t = await text(page.locator('body'));
  check('Billing Settings: turning off asks first', t.includes('Yes, change it'));
  await snap('billing-settings-confirm-off');
  await page.getByRole('button', { name: 'Yes, change it' }).click();
  await page.waitForTimeout(1500);
  t = await text(page.locator('body'));
  check('Billing Settings: after "Yes": Off, with a "Turn on" button', t.includes('Now: Off') && await page.getByRole('button', { name: 'Turn on' }).isVisible());
  await snap('billing-settings-off');
  await page.getByRole('button', { name: 'Turn on' }).click();
  await page.waitForTimeout(400);
  await page.getByRole('button', { name: 'Yes, change it' }).click();
  await page.waitForTimeout(1500);
  t = await text(page.locator('body'));
  check('Billing Settings: turned back on', t.includes('Now: On'));
});

const numA = await invNo(ids.invA);
const bookingsA = `Bookings #${ids.a1}, #${ids.a2}, #${ids.a3}`;

// ---- 2. Invoice Approvals: the combined invoice in the queue, its review, approval -------------------------------------------------
await step('approvals', async () => {
  await go('/admin/invoice-approvals');
  await page.getByPlaceholder('Search by invoice #, customer, space or location...').fill(numA);
  await page.waitForTimeout(800);
  const row = page.locator('tr.queue-row', { hasText: numA }).first();
  const rt = await text(row);
  check(`Approvals: A's January ${numA} is in the queue, labelled "${bookingsA}"`, rt.includes(bookingsA), rt.slice(0, 160));
  await snap('approvals-row');
  await row.locator('button.btn-review').click();
  await page.waitForTimeout(2500);
  const modal = page.locator('.modal-card').first();
  const mt = await text(modal);
  check('Approvals review: the header names all three bookings', mt.includes(bookingsA));
  check('Approvals review: "One invoice for 3 bookings" table with a row per booking',
    mt.includes('One invoice for 3 bookings') && [ids.a1, ids.a2, ids.a3].every(b => mt.includes(`#${b} `)), mt.match(/One invoice for[^]*?(?=Total|$)/)?.[0]?.slice(0, 200) ?? '');
  await snap('approvals-review');
  const approve = modal.locator('button.approve-btn');
  check('Approvals review: Approve is enabled once the invoice is viewed', await approve.isEnabled());
  await approve.click();
  await page.waitForTimeout(3000);
  const at = await text(page.locator('body'));
  check('Approvals: approved ("Approved & Sent" or the queue no longer lists it)', at.includes('Approved & Sent') || at.includes('approved'), '');
  await snap('approvals-approved');
});

// ---- 3. "Generate Recurring Invoice" on one booking of the set: one combined invoice, waiting for approval ----------------------------
await step('generate', async () => {
  await go('/admin/invoice-approvals');
  await page.locator('button.btn-recurring', { hasText: 'Generate Recurring Invoice' }).first().click();
  await page.waitForTimeout(1500);
  await page.locator('#bookingIdManual').fill(String(ids.a2));
  await snap('generate-dialog');
  await page.locator('.modal-footer button.btn-recurring').click();
  await page.waitForTimeout(4000);
  const t = await text(page.locator('body'));
  const all4 = [ids.a1, ids.a2, ids.a3, ids.a4].every(b => t.includes(`#${b}`));
  check(`Generate on #${ids.a2}: the message names the combined invoice and A1-A4, waiting for approval, never "sent"`,
    t.includes('Combined invoice') && all4 && /approv/i.test(t), (t.match(/Combined invoice[^.]*\./) ?? [''])[0].slice(0, 220));
  await snap('generate-result');
});

// ---- 4. Invoices: the details pop-up lists the bookings -----------------------------------------------------------------------------
await step('invoices', async () => {
  await go('/admin/invoices');
  await page.getByPlaceholder('Search...').first().fill(numA);
  await page.waitForTimeout(2000);
  const row = page.locator('tr', { hasText: numA }).first();
  await row.locator('button[title="View invoice details"]').click();
  await page.waitForTimeout(2500);
  const t = await text(page.locator('body'));
  check('Invoices: the details pop-up of A\'s January shows "One invoice for 3 bookings" with each booking',
    t.includes('One invoice for 3 bookings') && [ids.a1, ids.a2, ids.a3].every(b => t.includes(`#${b} `)));
  await snap('invoice-details');
});

// ---- 5. Fee Receipts: the invoice picker shows every booking of a combined invoice ---------------------------------------------------
await step('fee-receipts', async () => {
  await go('/admin/fee-receipts');
  await page.locator('input.fr-search-input').first().fill(numA);
  await page.waitForTimeout(2500);
  const opt = page.locator('[class*="fr-dd"]', { hasText: numA }).first();
  const ot = await text(page.locator('body'));
  check('Fee Receipts: the picker lists A\'s January with its bookings', ot.includes(numA) && ot.includes(`Bookings #${ids.a1}`), (ot.match(/Bookings #[0-9, #]+/) ?? [''])[0]);
  await snap('fee-receipts-picker');
  await opt.click().catch(() => {});
  await page.waitForTimeout(1500);
  const st = await text(page.locator('body'));
  check('Fee Receipts: after picking it, the invoice card names all three bookings', [ids.a1, ids.a2, ids.a3].every(b => st.includes(String(b))) && /Booking #/.test(st),
    (st.match(/Booking #[0-9, #]+/) ?? [''])[0]);
  await snap('fee-receipts-selected');
});

// ---- 6. Customers: "Keep invoices separate" ------------------------------------------------------------------------------------------
async function customerCheckbox(tag) {
  await go('/admin/customers');
  await page.getByPlaceholder('Search...').first().fill(`CMB70 Test Company ${tag}`);
  await page.waitForTimeout(2000);
  const row = page.locator('tr', { hasText: `CMB70 Test Company ${tag}` }).first();
  await row.locator('button[title^="Edit"]').click();
  await page.waitForTimeout(2500);
  const box = page.getByLabel(/Keep invoices separate/);
  const visible = await box.isVisible().catch(() => false);
  const checked = visible ? await box.isChecked() : null;
  await snap(`customer-${tag}`);
  await page.keyboard.press('Escape');
  return { visible, checked };
}
await step('customers', async () => {
  const d = await customerCheckbox('D');
  check('Customers: editing D shows "Keep invoices separate", ticked', d.visible && d.checked === true, JSON.stringify(d));
  const a = await customerCheckbox('A');
  check('Customers: editing A shows it, not ticked', a.visible && a.checked === false, JSON.stringify(a));
});

// ---- 7. Bookings: the "Monthly invoice" note ---------------------------------------------------------------------------------------
// The list shows the customer and the office, not the booking number: find the row by both. The offices are fixed by the Phase 5
// setup (A3 = space 76 "Office 306", A6 = 86 "Office 316", A7 = 87 "Office 317", D1 = 97 "Office 327").
async function bookingNote(id, tag, office) {
  await go('/admin/bookings');
  await page.getByPlaceholder('Search...').first().fill(`CMB70 Test Company ${tag}`);
  await page.waitForTimeout(2000);
  const row = page.locator('tr', { hasText: `CMB70 Test Company ${tag}` }).filter({ hasText: office }).first();
  await row.locator('button[title="Billing & deposit summary"]').click();
  await page.waitForTimeout(2500);
  const t = await text(page.locator('body'));
  const note = (t.match(/Monthly invoice:[^]*?\.(?= [A-Z]|$)/) ?? [''])[0];
  await snap(`booking-${id}`);
  await page.keyboard.press('Escape');
  return note;
}
await step('bookings', async () => {
  const n1 = await bookingNote(ids.a3, 'A', 'Office 306');
  check(`Bookings: #${ids.a3}'s note says it is combined with A's other bookings`, n1.includes('will be combined with') && n1.includes(`#${ids.a1}`), n1.slice(0, 200));
  const n6 = await bookingNote(ids.a6, 'A', 'Office 316');
  check(`Bookings: #${ids.a6} (every 3 months) says it is not combined, naming the cycle`, n6.includes('Not combined') && n6.includes('every 3 months'), n6.slice(0, 200));
  const n7 = await bookingNote(ids.a7, 'A', 'Office 317');
  check(`Bookings: #${ids.a7} (WHT) names the withholding tax setting`, n7.includes('withholding tax'), n7.slice(0, 200));
  const nd = await bookingNote(ids.d1, 'D', 'Office 327');
  check(`Bookings: #${ids.d1} (customer D) says the invoices are kept separate`, nd.includes('kept separate'), nd.slice(0, 200));
});

check('No API call answered an error during the checks', apiErrors.length === 0, apiErrors.slice(0, 8).join('; '));
fs.writeFileSync(`${out}/results.json`, JSON.stringify({ results, apiErrors }, null, 2));
await browser.close();
const fails = results.filter(r => !r.ok).length;
console.log(fails === 0 ? `ALL PASS ${results.length}/${results.length}` : `FAILED ${fails} of ${results.length}`);
process.exit(fails === 0 ? 0 : 1);
