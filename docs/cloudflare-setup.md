# Serving textures and meshes through Cloudflare

**Status: test stage.** GridGate doesn't have a Cloudflare setting yet. This guide covers the Cloudflare side, which you do by hand.
The grid side (pointing the regions at Cloudflare) is still done by hand on a test grid. When the GridGate setting exists,
this guide will say where it is. The design is in
[`superpowers/specs/2026-11-04-cloudflare-assets-design.md`](superpowers/specs/2026-11-04-cloudflare-assets-design.md).

Cloudflare is an **option**, the way Rapier is: a grid works without it. You turn it on if you want visitors' viewers to
download textures and meshes from Cloudflare's servers near them, instead of from your own computer.

What you need:

- A domain you own, for example `yourgrid.com`. It can be bought anywhere (Dynu, Namecheap, ...). About $10 a year.
- A free Cloudflare account.
- Root access to the computer that runs your grid.

Logins and region traffic don't go through Cloudflare. Only textures and meshes do, at an address such as
`assets.yourgrid.com`.

The menu names below are the ones Cloudflare used in December 2026. Cloudflare renames things now and then, so look
for something close if a name doesn't match.

## 1. Let Cloudflare run your domain's DNS

Cloudflare can only create the `assets` address if it runs your domain's DNS. A record added where you bought the
domain doesn't work with a Cloudflare Tunnel on the free plan.

1. In the Cloudflare dashboard, click **Add a domain**.
   - Older guides call this **Add a site**. It's the same thing.
   - Asked whether the domain is new, existing or a transfer, pick **existing**. "Transfer" moves the registration
     itself to Cloudflare and costs a year's fee. "New" buys another domain. Neither is needed.
2. Type your domain, for example `yourgrid.com`.
3. A page of **AI search, agent and training** settings and **Import DNS records** comes next. None of it matters
   for GridGate. Keep the defaults, or block "Training" if you'd rather AI crawlers didn't read your site. Leave
   **Import DNS records** on **Automatic**.
4. Pick the **Free** plan. It is at the bottom of the plan list.
5. Cloudflare shows **two nameservers**, like `anna.ns.cloudflare.com` and `bob.ns.cloudflare.com`.
6. Where you bought the domain, open the domain's **name servers** setting, replace the existing ones with
   Cloudflare's two, and save. Skip any "connect to Cloudflare" shortcut: changing the name servers by hand is enough.
7. Wait until Cloudflare shows the domain as **Active**. Cloudflare sends an email. It's often under an hour, at
   most a day.

**If you use dynamic DNS** with that domain (for example Dynu or No-IP keeping `yourgrid.com` pointed at your home IP),
that updating stops once Cloudflare runs the DNS. Copy every record you use into Cloudflare before step 6, and use a
dynamic DNS updater that works with Cloudflare for any name that points at your home IP. The `assets` address
itself doesn't need your home IP: the tunnel connects out from your computer.

## 2. Create the tunnel

The tunnel is a small program, `cloudflared`, on your grid computer. It connects **out** to Cloudflare, so you open
no port on your router.

1. In the dashboard, open **Zero Trust**. The first time, it may ask for a team name and a plan: pick **Free**.
2. **Networks → Tunnels** (sometimes **Connectors**) → **Create a tunnel** → **Cloudflared**. Name it, for example
   `gridgate`, and save.
3. Under **Install and run a connector**, pick your system (**Debian**, **64-bit**, or **Windows**). Cloudflare shows
   commands to copy.
4. Run them on the grid computer:
   - **On Debian, as root** (`su -` first). Leave out the word `sudo`: a fresh Debian with a root password has no
     `sudo`, and you're already root.
   - The last command looks like `cloudflared service install eyJ...`. The long `eyJ...` part is the **tunnel's
     secret**. Don't paste it into a chat, a forum post or a bug report. Anyone with it can run your tunnel.
5. Wait until the connector shows **Connected**, then click **Next**.

## 3. Send `assets.yourgrid.com` to the grid

On the next screen (**Public hostname** or **Route traffic**):

| Field | Enter |
|---|---|
| Subdomain | `assets` |
| Domain | `yourgrid.com` |
| Path | leave empty |
| Service type | `HTTP` |
| URL | `localhost:8002` |

Save. Cloudflare creates the DNS record itself: **don't** add an `assets` record by hand, and don't point it at an IP
address. Port 8002 is the grid's public Robust port, which serves textures and meshes.

## 4. Allow only textures and meshes

Without this rule, the tunnel would put **all** of port 8002 on the internet, logins included.

1. Back in the main dashboard, click your domain → **Security → Security rules** (or **WAF → Custom rules**) →
   **Create rule → Custom rule**.
2. Name it `assets only`, click **Edit expression**, and paste (with your own domain):

   ```
   (http.host eq "assets.yourgrid.com" and not starts_with(http.request.uri.path, "/CAPS/GetTexture") and not starts_with(http.request.uri.path, "/CAPS/GetMesh") and not starts_with(http.request.uri.path, "/CAPS/ViewerAsset"))
   ```

3. Action: **Block**. **Deploy**.

## 5. Let Cloudflare keep copies

Textures and meshes never change once stored, so Cloudflare can keep each one for a year.

1. Your domain → **Caching → Cache Rules → Create rule**. Name it `assets cache`.
2. **Custom filter expression**: **Hostname** **equals** `assets.yourgrid.com`.
3. **Cache eligibility**: **Eligible for cache**.
4. **Edge TTL**: **Ignore cache-control header and use this TTL**, **1 year**.
5. **Browser TTL**: **Override origin**, **1 year**.
6. **Cache key**: leave as it is (the query string must stay in it). **Deploy**.

## Don't put the website through the tunnel yet

It's tempting to add a second hostname for the GridGate website (port 8001). Don't, for now: through the tunnel every
visitor seems to come from the grid computer itself, so the **allowed networks** list on the Security page could let
anyone on the internet reach the staff pages. GridGate needs a change to read the visitor's real address from
Cloudflare first.
