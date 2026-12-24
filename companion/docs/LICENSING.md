# ESPCon Pro licences

ESPCon is free. **ESPCon Pro** unlocks two things:

| Feature | Free | Pro |
|---|---|---|
| Recording, editing and binding macros | Yes | Yes |
| **Playing** macros on the Switch (key binds and "Test on the Switch") | — | Yes |
| Importing and organising the amiibo library | Yes | Yes |
| **Tapping** amiibo onto the board (manual, shortcut key, tray, auto-tap) | — | Yes |
| Everything else (controls, profiles, firmware updates, …) | Yes | Yes |

A licence belongs to **one board**. Buyers bring their own ESP32 and buy a licence key that activates
a number of boards (for example 3).

## How it fits together

```
 shop ──(licence key ESPC-XXXX-XXXX-XXXX by email)──▶ buyer
                                                     │ enters it on the Licence page
 app ──POST /activate {key, boardId}──▶ licence server (Cloudflare Worker)
     ◀── signed licence for that board ──┘   checks the key, counts the board, signs
 app ──SET_LICENCE──▶ board (NVS)   and a copy in %AppData%\ESPCon\licences\<BOARDID>.lic
```

- **Board id** = the ESP32's factory MAC from eFuse (`esp_efuse_mac_get_default`), reported in
  `HELLO_RESP` by firmware 1.0.4+ (docs/PROTOCOL.md). The Bluetooth address isn't used: it changes
  with the controller type. Shown as `AA:BB:CC:DD:EE:FF` on the Licence page.
- **Offline check.** The app verifies the licence's ECDSA P-256 signature with the public keys in
  `keys/licence-trusted/` (compiled in), and that it names the connected board and hasn't expired.
  After activation no network is needed.
- **Stored on the board**, so the board is Pro on any PC. The app keeps a copy and writes it back if
  the board was erased (full flash erase or a new board-side NVS). `FACTORY_RESET` keeps it.
- **Re-activating the same board is free**: the server counts distinct boards per key, so reinstalling
  Windows or reflashing doesn't use up an activation.
- **Remove** on the Licence page frees the activation on the server (if this PC activated it), then
  erases the board's licence and the app copy.

Boards with firmware older than 1.0.4 can't report a board id: the Licence page asks for a firmware
update. Without a board connected, nothing is locked (there's nothing to play into).

## Licence format

A licence document (UTF-8 JSON, camelCase):

```json
{"format":1,"id":"L-20261224-953DBCA0","edition":"pro","boardId":"02:4A:43:45:53:4E","issued":"2026-12-24T22:17:35+00:00"}
```

| Field | Meaning |
|---|---|
| `format` | 1. Other values are refused ("update the app"). |
| `id` | Licence id, for support. Letters, digits, `-`, `_`, `.`. |
| `edition` | `pro` unlocks macros and amiibo. Unknown editions unlock nothing. |
| `boardId` | `AA:BB:CC:DD:EE:FF`, upper-case. |
| `issued` | ISO 8601. |
| `expires` | Optional ISO 8601. Missing = never expires. |

It travels in an **envelope**, the same in `.lic` files, on the board and in server responses
(at most 1024 bytes):

```json
{"licence":"<base64 of the document bytes>","signature":"<base64, 64 bytes>","keyId":"b3f56c1919eeb676"}
```

- `signature` = ECDSA P-256 over SHA-256 of the exact document bytes, IEEE P1363 (r‖s, 64 bytes).
  Web Crypto's `ECDSA` sign output is already in this form.
- `keyId` = first 8 bytes of SHA-256 over the public key's DER SubjectPublicKeyInfo, as 16 lower-case
  hex digits (the same scheme as the firmware keys, keys/README.md).

Code: `src/JoyConEsp.Companion.Firmware/Licensing/Licence.cs` (format, `Licences.Issue`,
`LicenceVerifier`), `LicenceServerClient.cs`, and `src/JoyConEsp.Companion.App/Services/LicenceService.cs`.

## Licence server contract

Base URL: `LicensingEndpoints.ServerUrl` (`https://espcon.axonarcade.com/api/licence`, **placeholder:
the Worker doesn't exist yet**; until then Activate reports "isn't available yet" and licences can be
imported as files). HTTPS only, JSON bodies, 30 s timeout.

| Request | Body | Success | Errors |
|---|---|---|---|
| `POST /activate` | `{"key":"ESPC-…","boardId":"AA:…","app":"1.0.18"}` | 200, the envelope | `{"error":"<sentence for the user>"}` with 4xx |
| `POST /deactivate` | same | 200 (body ignored) | same |

Error messages are shown to the user as they are, so write them for buyers: "This key has been used
on 3 boards already. Remove it from a board you no longer use, or buy more activations." The app maps
404 and 429 to its own messages when the body has no `error`.

### Worker sketch

KV namespace `LICENCES` with one record per key: `{"max":3,"boards":{"02:4A:…":"L-…"},"revoked":false}`,
written by the shop integration (for example a Lemon Squeezy or Stripe webhook) when a key is sold.
Secrets: `LICENCE_PRIVATE_KEY` (PKCS#8 PEM) and `LICENCE_KEY_ID`.

```js
export default {
  async fetch(req, env) {
    const url = new URL(req.url);
    if (req.method !== "POST") return err(405, "Use POST.");
    const { key, boardId } = await req.json().catch(() => ({}));
    const board = normaliseBoard(boardId);
    if (!key || !board) return err(400, "Enter the licence key from your purchase email.");
    const rec = await env.LICENCES.get(key.trim().toUpperCase(), "json");
    if (!rec || rec.revoked) return err(404, "This licence key isn't valid. Check it against your purchase email.");

    if (url.pathname.endsWith("/deactivate")) {
      delete rec.boards[board];
      await env.LICENCES.put(key.trim().toUpperCase(), JSON.stringify(rec));
      return new Response("{}", { headers: { "content-type": "application/json" } });
    }
    if (!url.pathname.endsWith("/activate")) return err(404, "Unknown request.");

    if (!rec.boards[board] && Object.keys(rec.boards).length >= rec.max)
      return err(403, `This key is active on ${rec.max} boards already. Remove it from one on its Licence page, or buy more activations.`);

    const issued = new Date().toISOString().replace(/\.\d+Z$/, "+00:00");
    const id = rec.boards[board] ?? `L-${issued.slice(0, 10).replaceAll("-", "")}-${hex(4)}`;
    const doc = new TextEncoder().encode(JSON.stringify({ format: 1, id, edition: "pro", boardId: board, issued }));
    const sig = await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, await signingKey(env), doc);
    rec.boards[board] = id;
    await env.LICENCES.put(key.trim().toUpperCase(), JSON.stringify(rec));
    return Response.json({ licence: b64(doc), signature: b64(new Uint8Array(sig)), keyId: env.LICENCE_KEY_ID });
  },
};

const err = (status, error) => Response.json({ error }, { status });
const b64 = (bytes) => btoa(String.fromCharCode(...bytes));
const hex = (n) => [...crypto.getRandomValues(new Uint8Array(n))].map((b) => b.toString(16).padStart(2, "0")).join("").toUpperCase();
function normaliseBoard(s) {
  const h = String(s ?? "").replace(/[:\- ]/g, "").toUpperCase();
  return /^[0-9A-F]{12}$/.test(h) && h !== "000000000000" ? h.match(/../g).join(":") : null;
}
async function signingKey(env) {
  const der = Uint8Array.from(atob(env.LICENCE_PRIVATE_KEY.replace(/-----[^-]+-----|\s/g, "")), (c) => c.charCodeAt(0));
  return crypto.subtle.importKey("pkcs8", der, { name: "ECDSA", namedCurve: "P-256" }, false, ["sign"]);
}
```

Add rate limiting (Cloudflare's rate-limiting rules on `/api/licence/*`) so keys can't be guessed,
and make keys long enough (for example 16 random base32 characters after `ESPC-`).

## Testing with the development key

The development licence key is `keys/licence-dev/private.pem` (never committed) with its public half
`keys/licence-trusted/licence-dev-b3f56c1919eeb676.pem`. Debug and release builds currently trust it,
so **replace it before selling** (keys/README.md).

```powershell
# the board id is on the Licence page; the demo board (--demo) is 02:4A:43:45:53:4E
dotnet run --project tools/JoyConEsp.SignTool -- licence issue --key keys/licence-dev/private.pem `
    --board 02:4A:43:45:53:4E --out C:\temp\           # writes C:\temp\024A4345534E.lic
dotnet run --project tools/JoyConEsp.SignTool -- licence issue --key keys/licence-dev/private.pem `
    --board 02:4A:43:45:53:4E --expires 2027-01-31 --out C:\temp\trial.lic
dotnet run --project tools/JoyConEsp.SignTool -- licence verify C:\temp\024A4345534E.lic --board 02:4A:43:45:53:4E
```

Then **Licence → Import…** in the app, or copy the file into `%AppData%\ESPCon\licences\` (or
`<JOYCONESP_DATA_DIR>\data\licences\` for a test copy) and reconnect the board.

## Limits

The check runs in the app, and .NET code can be decompiled and patched, so a determined person can
remove it. The design keeps honest buyers from noticing it (offline, per board, survives reinstalls)
and makes casual sharing pointless (a licence file only works on one board). Don't spend more on
obfuscation than piracy would cost you.
