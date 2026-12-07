// Draws the fixtures: 30 phone screenshots at 1080x2340 (360x780 CSS px at 3x), ten kinds of screen, three each,
// each holding one invented value a person would later search for. Writes <id>.png and fixtures.json (id, kind, value,
// file, px). Run from fixtures/ with Playwright's Chromium and the Liberation fonts installed:
//   cd tools/photo-check/fixtures && node ../render.mjs
// CHROME names another Chromium build.
import { chromium } from "playwright-core";
import { writeFileSync } from "node:fs";

const esc = (s) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
const SANS = "font-family:'Liberation Sans',Arial,sans-serif";
const MONO = "font-family:'Liberation Mono',monospace";
const page = (bg, fg, body, font = SANS) =>
  `<!doctype html><html><body style="margin:0;width:360px;height:780px;overflow:hidden;background:${bg};color:${fg};${font};font-size:14px">${body}</body></html>`;

// A chat: a header and bubbles. msgs: [who, text], who "them" or "me".
function chat(theme, title, msgs) {
  const bubbles = msgs.map(([who, t]) => `<div style="display:flex;justify-content:${who === "me" ? "flex-end" : "flex-start"};margin:7px 10px"><div style="max-width:76%;padding:8px 11px;border-radius:9px;background:${who === "me" ? theme.me : theme.them};font-size:${theme.fs}px;line-height:1.35">${esc(t)}</div></div>`).join("");
  return page(theme.bg, theme.fg, `<div style="padding:12px 14px;background:${theme.head};font-size:16px;font-weight:600">${esc(title)}</div><div style="padding-top:8px">${bubbles}</div>`);
}

// A card screen: a title, an optional subtitle, and label/value rows. rows: [label, value]; the value is shown as written.
function card(theme, title, sub, rows, foot = "") {
  const r = rows.map(([k, v]) => `<div style="padding:10px 16px;border-bottom:1px solid ${theme.line}"><div style="font-size:${theme.fs - 3}px;color:${theme.muted}">${esc(k)}</div><div style="font-size:${theme.fs + 1}px;margin-top:3px;${theme.mono ? MONO : ""}">${esc(v)}</div></div>`).join("");
  return page(theme.bg, theme.fg, `<div style="padding:16px 16px 10px;background:${theme.head}"><div style="font-size:18px;font-weight:600">${esc(title)}</div>${sub ? `<div style="font-size:${theme.fs - 1}px;color:${theme.muted};margin-top:3px">${esc(sub)}</div>` : ""}</div>${r}<div style="padding:12px 16px;font-size:${theme.fs - 2}px;color:${theme.muted}">${foot}</div>`);
}

// A receipt: lines of [left, right] and a bold total.
function receipt(theme, title, lines, total) {
  const rows = lines.map(([a, b]) => `<div style="display:flex;justify-content:space-between;padding:4px 18px;font-size:${theme.fs}px"><span>${esc(a)}</span><span>${esc(b)}</span></div>`).join("");
  return page(theme.bg, theme.fg, `<div style="text-align:center;padding:16px;font-size:17px;font-weight:700">${esc(title)}</div><div style="${MONO};font-size:${theme.fs}px;padding-top:6px">${rows}</div><div style="display:flex;justify-content:space-between;padding:12px 18px;margin-top:10px;border-top:1px dashed #999;font-size:${theme.fs + 3}px;font-weight:700"><span>${esc(total[0])}</span><span>${esc(total[1])}</span></div>`);
}

const T = {
  wa: { bg: "#0b141a", fg: "#e9edef", head: "#202c33", me: "#005c4b", them: "#202c33", fs: 15, line: "#2a3942", muted: "#8696a0" },
  tg: { bg: "#17212b", fg: "#f5f5f5", head: "#242f3d", me: "#2b5278", them: "#182533", fs: 14, line: "#2b3945", muted: "#7f91a4" },
  im: { bg: "#ffffff", fg: "#000000", head: "#f6f6f6", me: "#1a82fb", them: "#e9e9eb", fs: 16, line: "#e5e5ea", muted: "#8e8e93" },
  ui: { bg: "#ffffff", fg: "#111111", head: "#f2f2f7", fs: 15, line: "#e5e5ea", muted: "#6b6b70" },
  dk: { bg: "#121212", fg: "#e6e6e6", head: "#1e1e1e", fs: 15, line: "#2c2c2c", muted: "#9a9a9a" },
  ma: { bg: "#f7f5ef", fg: "#222222", head: "#ebe7dc", fs: 15, line: "#dcd6c6", muted: "#77705f" },
  gr: { bg: "#eef3ee", fg: "#1c2a1c", head: "#dfe9df", fs: 15, line: "#c9d6c9", muted: "#5e6f5e" },
  so: { bg: "#fafafa", fg: "#202020", head: "#ffffff", fs: 14, line: "#e6e6e6", muted: "#808080" },
};

// The ten kinds. Each value is written exactly as the image writes it, so the value-in-reading count can find it.
const SHOTS = [
  // chats
  { id: "p01", kind: "chat", value: "4471", html: chat(T.wa, "Marta (building)", [["them", "Hi, the building gate code changed."], ["me", "Oh, what is it now?"], ["them", "Gate code is 4471, the old one stopped on Monday"], ["me", "Thanks, saved it"], ["them", "Bins are out on Thursday too"]]) },
  { id: "p02", kind: "chat", value: "VX-2291", html: chat(T.tg, "Vexo Parcels", [["them", "Your order is ready for collection."], ["me", "Great, where do I pick it up?"], ["them", "Bring this pickup reference: VX-2291 and photo ID"], ["me", "Will do"], ["them", "Open 9 to 6 on weekdays"]]) },
  { id: "p03", kind: "chat", value: "Dagny Halvorsen", html: chat(T.im, "Hotel Alcazar", [["me", "Hi, we arrive around five"], ["them", "Perfect. Please ask for Dagny Halvorsen at the front desk"], ["me", "Anyone else I should mention it to?"], ["them", "No, she has your room key ready"], ["me", "See you then"]]) },
  // receipts
  { id: "p04", kind: "receipt", value: "47,20", html: receipt(T.ma, "SUPERMERCADO LUNA", [["Leche entera 1L", "1,05"], ["Pan integral", "2,40"], ["Aceite oliva 1L", "6,85"], ["Pollo entero", "9,30"], ["Manzanas 1kg", "2,10"], ["Detergente", "12,90"], ["Queso curado", "8,75"], ["Cereales", "3,85"]], ["TOTAL EUR", "47,20"]) },
  { id: "p05", kind: "receipt", value: "3317", html: receipt(T.dk, "THE SALT HOUSE", [["Burrata starter", "11.50"], ["Lamb shoulder", "24.00"], ["Red wine glass x2", "14.00"], ["Sparkling water", "4.50"], ["Service 10%", "5.40"], ["Paid by card ending", "3317"]], ["TOTAL", "59.40"]) },
  { id: "p06", kind: "receipt", value: "CF-0937", html: receipt(T.so, "Bloom Coffee Co.", [["Flat white", "3.20"], ["Oat latte", "3.60"], ["Almond croissant", "2.80"]], ["ORDER CF-0937", "9.60"]) },
  // booking confirmations
  { id: "p07", kind: "booking", value: "K7Q2XP", html: card(T.ui, "Booking confirmed", "Hotel Alcazar, Lisbon", [["Booking reference", "K7Q2XP"], ["Check-in", "Fri 11 Dec, from 15:00"], ["Check-out", "Mon 14 Dec, by 11:00"], ["Guests", "2 adults"], ["Room", "Double, city view"]], "Show this reference at the front desk.") },
  { id: "p08", kind: "booking", value: "TQ9PLM4", html: card(T.ui, "Your train booking", "Lisbon to Porto", [["Booking code", "TQ9PLM4"], ["Departs", "Sat 12 Dec 08:45"], ["Coach", "3, seat 62"], ["Passengers", "1 adult"]], "Print or show this code at the gate.") },
  { id: "p09", kind: "booking", value: "Oskar Lindqvist", html: card(T.ui, "Reservation confirmed", "Casa Mirador", [["Name", "Oskar Lindqvist"], ["Party size", "2"], ["Date", "Sat 19 Dec"], ["Time", "21:00"], ["Table", "Terrace"]], "Please call if you are more than 10 minutes late.") },
  // settings
  { id: "p10", kind: "settings", value: "Y3VWUCXT", html: card(T.gr, "About phone", "", [["Model", "Pixel 8a"], ["Android version", "15"], ["Build number", "BP1A.250305.020"], ["Serial number", "Y3VWUCXT"], ["Storage used", "79.2 GB of 128 GB"]]) },
  { id: "p11", kind: "settings", value: "tomas.riveiro@mailbox.example", html: card(T.gr, "Account recovery", "Google account", [["Recovery email", "tomas.riveiro@mailbox.example"], ["Recovery phone", "+34 *** *** 281"], ["Two-step verification", "On"]]) },
  { id: "p12", kind: "settings", value: "884019", html: card(T.gr, "Device settings", "Security", [["Device code", "884019"], ["Screen lock", "PIN"], ["Auto-lock", "After 5 minutes"], ["Find my device", "On"]]) },
  // boarding passes
  { id: "p13", kind: "boarding", value: "14C", html: card(T.ui, "Boarding pass", "IB 3162 Madrid to Porto", [["Passenger", "Ines Caldeira"], ["Seat", "14C"], ["Group", "3"], ["Boarding", "07:15"], ["Gate", "B22"]]) },
  { id: "p14", kind: "boarding", value: "B22", html: card(T.ui, "Boarding pass", "VY 1412 Barcelona to Lisbon", [["Passenger", "Pau Serra"], ["Seat", "21A"], ["Boarding", "18:35"], ["Gate", "B22"], ["Flight", "VY 1412"]]) },
  { id: "p15", kind: "boarding", value: "ZJ4R8W", html: card(T.ui, "Boarding pass", "Passenger Ines Caldeira", [["Booking reference", "ZJ4R8W"], ["From", "Madrid MAD"], ["To", "Porto OPO"], ["Date", "Thu 11 Dec"], ["Seat", "9F"]]) },
  // delivery tracking
  { id: "p16", kind: "delivery", value: "JD0038291GB", html: card(T.ma, "Track your parcel", "Out for delivery", [["Tracking number", "JD0038291GB"], ["Carrier", "Royal Mail Tracked 48"], ["Status", "With driver, 14 stops away"], ["Estimated", "Today, 16:40"]]) },
  { id: "p17", kind: "delivery", value: "6638", html: card(T.ma, "Delivery", "Parcel locker, Moor Lane", [["Locker", "Bay 14"], ["Collection code", "6638"], ["Expires", "Sun 13 Dec"], ["Item", "1 parcel, 2.1 kg"]]) },
  { id: "p18", kind: "delivery", value: "Pieter van Dijk", html: card(T.ma, "Your delivery", "Driver", [["Driver", "Pieter van Dijk"], ["Vehicle", "White van, AB 22 XKM"], ["Arriving", "About 12 minutes"], ["Stops before you", "3"]]) },
  // bank transfers
  { id: "p19", kind: "bank", value: "INV-7741-LOR", html: card(T.dk, "Transfer complete", "Sent to Lorenza Property", [["Amount", "EUR 845.00"], ["Reference", "INV-7741-LOR"], ["From", "Current account ••4418"], ["Date", "Mon 1 Dec 09:12"]]) },
  { id: "p20", kind: "bank", value: "1,250.00", html: card(T.dk, "Payment sent", "To N. Okonkwo", [["Amount", "EUR 1,250.00"], ["Recipient", "N. Okonkwo"], ["Payment type", "Instant transfer"], ["Fee", "0.00"]]) },
  { id: "p21", kind: "bank", value: "GYM-JUN-22", html: card(T.dk, "Payment confirmed", "Brightfit Gym", [["Reference", "GYM-JUN-22"], ["Amount", "EUR 29.90"], ["Card", "Visa ••4418"], ["Status", "Completed"]]) },
  // Wi-Fi passwords
  { id: "p22", kind: "wifi", value: "Maple-Ridge-7392", html: card(T.ui, "Wi-Fi", "Home network", [["Network", "HOME-5G"], ["Security", "WPA2/WPA3"], ["Password", "Maple-Ridge-7392"], ["Auto-connect", "On"]]) },
  { id: "p23", kind: "wifi", value: "vB4kQ9mZ2", html: card(T.ui, "Share Wi-Fi", "Scan or type the password", [["Network name", "Flat3-Net"], ["Password", "vB4kQ9mZ2"], ["Band", "5 GHz"]]) },
  { id: "p24", kind: "wifi", value: "tulip-harbour-58", html: card(T.ui, "Guest network", "Enabled", [["Network", "Guests-Harbour"], ["Password", "tulip-harbour-58"], ["Expires", "Never"], ["Devices", "2 connected"]]) },
  // error dialogs
  { id: "p25", kind: "error", value: "4082", html: card(T.dk, "Sync stopped", "Photos", [["Error", "Error 4082: couldn't upload photos"], ["Waiting", "214 photos"], ["Retry", "Automatically in 15 minutes"]], "Tap to retry now.") },
  { id: "p26", kind: "error", value: "0x3F7A", html: card(T.ui, "Page not loaded", "Chrome", [["Error", "ERR_CONN_RESET"], ["Code", "0x3F7A"], ["Address", "shop.example.net"], ["Suggestion", "Check your connection and reload"]]) },
  { id: "p27", kind: "error", value: "DECL-19", html: card(T.ui, "Payment declined", "Card ••4418", [["Reason", "Declined by the bank"], ["Code", "DECL-19"], ["Merchant", "Brightfit Gym"], ["Amount", "EUR 29.90"]], "Contact your bank or try another card.") },
  // calendar
  { id: "p28", kind: "calendar", value: "vrq-tbxk-ahw", html: card(T.im, "Design review", "Thu 11 Dec, 10:00 to 10:45", [["Video call", "meet.google.com/vrq-tbxk-ahw"], ["Organiser", "Ana Pereira"], ["Guests", "5"], ["Calendar", "Work"]]) },
  { id: "p29", kind: "calendar", value: "Iker Zubiaurre", html: card(T.im, "Padel", "Sat 12 Dec, 17:30", [["Court", "Court 4"], ["With", "Iker Zubiaurre"], ["Booked by", "Me"], ["Reminder", "1 hour before"]]) },
  { id: "p30", kind: "calendar", value: "18:15", html: card(T.im, "Parents evening", "Oakfield Primary, Thu 11 Dec", [["Starts", "18:15"], ["Room", "Year 4 classroom"], ["Teacher", "Mrs. Alder"], ["Calendar", "Family"]]) },
];

const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
const fixtures = [];
for (const s of SHOTS) {
  const p = await browser.newPage({ viewport: { width: 360, height: 780 }, deviceScaleFactor: 3 });
  await p.setContent(s.html);
  const file = `${s.id}.png`;
  await p.screenshot({ path: file });
  await p.close();
  fixtures.push({ id: s.id, kind: s.kind, value: s.value, file, px: [1080, 2340] });
}
await browser.close();
writeFileSync("fixtures.json", JSON.stringify(fixtures, null, 1));
console.log(fixtures.length, "screenshots written");
