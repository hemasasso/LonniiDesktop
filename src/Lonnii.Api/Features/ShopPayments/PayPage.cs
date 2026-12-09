namespace Lonnii.Api.Features.ShopPayments;

/// <summary>
/// The page a customer opens by scanning a till's QR code (<c>/p/{code}</c>): one small file, no outside
/// script or font, works on any phone browser. It reads <c>/api/p/{code}</c>, shows the shop and the amount
/// the till waits for, takes the operator, number and OTP, and follows the payment until it is confirmed.
/// </summary>
public static class PayPage
{
    public static void MapPayPage(this IEndpointRouteBuilder app) =>
        app.MapGet("/p/{code}", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Frame-Options"] = "DENY";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:";
            return Results.Content(Html, "text/html; charset=utf-8");
        }).AllowAnonymous().ExcludeFromDescription();

    /// <summary>The Orange Money / Moov Money logos on the operator buttons (built into the API, cached a day).</summary>
    public static void MapPayLogos(this IEndpointRouteBuilder app) =>
        app.MapGet("/p/img/{name}", (string name, HttpContext http) =>
        {
            if (name is not ("orange-money.png" or "moov-money.png")) return Results.NotFound();
            var stream = typeof(PayPage).Assembly.GetManifestResourceStream("paylogo." + name);
            if (stream is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Stream(stream, "image/png");
        }).AllowAnonymous().ExcludeFromDescription();

    private const string Html = """
<!DOCTYPE html>
<html lang="fr">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<title>Paiement - Lonnii</title>
<style>
  *{box-sizing:border-box} body{margin:0;font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:#f3f4f6;color:#111827}
  .wrap{max-width:420px;margin:0 auto;padding:20px 16px 40px}
  .brand{display:flex;align-items:center;justify-content:center;gap:6px;font-size:13px;font-weight:600;color:#047857;margin-bottom:12px}
  .brand svg{width:16px;height:16px;flex:none}
  .initials{width:72px;height:72px;margin:0 auto 10px;border-radius:50%;background:#1d4ed8;color:#fff;font-size:28px;font-weight:800;display:flex;align-items:center;justify-content:center}
  .initials.hide{display:none}
  .logo{display:block;width:72px;height:72px;margin:0 auto 10px;border-radius:14px;object-fit:cover;background:#f3f4f6}
  .card{background:#fff;border-radius:14px;padding:20px;box-shadow:0 1px 3px rgba(0,0,0,.08)}
  .shop{font-size:18px;font-weight:700;text-align:center}
  .amount{font-size:34px;font-weight:800;text-align:center;margin:10px 0 18px}
  .muted{color:#6b7280;font-size:14px;text-align:center}
  .ops{display:flex;gap:10px;margin-bottom:14px}
  .op{flex:1;padding:14px 8px;border:2px solid #e5e7eb;border-radius:10px;background:#fff;font-size:15px;font-weight:700;cursor:pointer}
  .op img{display:block;height:34px;max-width:100%;margin:0 auto 6px;object-fit:contain}
  .op span{display:block;font-size:13px}
  .op.on.orange{border-color:#ff7900;background:#fff4eb} .op.on.moov{border-color:#0057a8;background:#eef5ff}
  label{display:block;font-size:13px;font-weight:600;margin:10px 0 6px}
  input{width:100%;padding:14px;font-size:18px;border:1px solid #d1d5db;border-radius:10px;letter-spacing:1px}
  .hint{font-size:13px;color:#6b7280;margin-top:6px}
  button.pay{width:100%;margin-top:18px;padding:16px;font-size:17px;font-weight:700;border:0;border-radius:10px;background:#16a34a;color:#fff}
  button.pay:disabled{opacity:.5}
  .msg{margin-top:14px;padding:12px;border-radius:10px;font-size:15px;text-align:center}
  .err{background:#fef2f2;color:#b91c1c} .ok{background:#ecfdf5;color:#047857;font-size:20px;font-weight:700} .wait{background:#eff6ff;color:#1d4ed8}
  .hide{display:none}
</style>
</head>
<body>
<div class="wrap">
  <div class="brand"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 2l8 3v6c0 5-3.4 9.3-8 11-4.6-1.7-8-6-8-11V5z"/><rect x="9" y="11" width="6" height="5" rx="1"/><path d="M10 11V9.5a2 2 0 0 1 4 0V11"/></svg>Paiement sécurisé par Lonnii</div>
  <div class="card">
    <img class="logo hide" id="logo" alt="">
    <div class="initials hide" id="initials"></div>
    <div class="shop" id="shop">…</div>
    <div id="none" class="muted hide"></div>
    <div id="form" class="hide">
      <div class="amount" id="amount"></div>
      <div class="ops">
        <button type="button" class="op orange" data-op="11"><img src="/p/img/orange-money.png" alt=""><span>Orange Money</span></button>
        <button type="button" class="op moov" data-op="12"><img src="/p/img/moov-money.png" alt=""><span>Moov Money</span></button>
      </div>
      <label for="phone">Votre numéro</label>
      <input id="phone" inputmode="numeric" autocomplete="tel" maxlength="14" placeholder="70 00 00 00">
      <div id="otpBox" class="hide">
        <label for="otp">Code OTP Orange</label>
        <input id="otp" inputmode="numeric" autocomplete="one-time-code" maxlength="8" placeholder="••••••">
        <div class="hint">Composez <b>*144*4*6#</b> sur ce téléphone pour obtenir le code de ce montant.</div>
      </div>
      <div id="moovHint" class="hint hide">Vous recevrez une demande de confirmation sur votre téléphone Moov.</div>
      <button class="pay" id="pay" disabled>Payer</button>
    </div>
    <div id="msg" class="msg hide"></div>
  </div>
</div>
<script>
(function () {
  var code = location.pathname.split('/').filter(Boolean).pop();
  var api = '/api/p/' + encodeURIComponent(code);
  var op = 0, polling = null, amount = 0;
  var $ = function (id) { return document.getElementById(id); };
  function fcfa(n) { return String(Math.round(n)).replace(/\B(?=(\d{3})+(?!\d))/g, ' ') + ' FCFA'; }
  function show(text, kind) { var m = $('msg'); m.textContent = text; m.className = 'msg ' + kind; }
  function check() {
    var digits = $('phone').value.replace(/\D/g, '');
    $('pay').disabled = !(op && digits.length === 8 && (op !== 11 || $('otp').value.replace(/\D/g, '').length >= 4));
  }
  function load() {
    fetch(api).then(function (r) { return r.json().then(function (d) { return { ok: r.ok, d: d }; }); }).then(function (x) {
      if (!x.ok) { $('shop').textContent = 'Code inconnu'; $('none').textContent = x.d.error || 'Ce code n\'existe pas.'; $('none').className = 'muted'; return; }
      var d = x.d;
      $('shop').textContent = d.shopName;
      var logo = $('logo');
      logo.onload = function () { logo.className = 'logo'; };
      // No photo for this shop on our server: its initials instead, so the customer still sees whose page it is.
      logo.onerror = function () {
        var i = $('initials');
        i.textContent = (d.shopName || '?').split(/\s+/).filter(Boolean).slice(0, 2).map(function (w) { return w[0].toUpperCase(); }).join('');
        i.className = 'initials';
      };
      logo.src = api + '/logo';
      if (d.waiting) {
        amount = d.amount; $('amount').textContent = fcfa(d.amount);
        $('form').className = ''; $('none').className = 'muted hide';
        // The cashier already picked the operator: show only that one, chosen.
        if (d.operatorId === 11 || d.operatorId === 12) {
          Array.prototype.forEach.call(document.querySelectorAll('.op'), function (b) {
            if (+b.getAttribute('data-op') === d.operatorId) b.click(); else b.style.display = 'none';
          });
        }
      } else {
        $('form').className = 'hide'; $('none').textContent = d.message || ''; $('none').className = 'muted';
      }
    }).catch(function () { show('Connexion impossible. Vérifiez votre internet et réessayez.', 'err'); });
  }
  Array.prototype.forEach.call(document.querySelectorAll('.op'), function (b) {
    b.addEventListener('click', function () {
      op = +b.getAttribute('data-op');
      Array.prototype.forEach.call(document.querySelectorAll('.op'), function (x) { x.classList.toggle('on', x === b); });
      $('otpBox').className = op === 11 ? '' : 'hide';
      $('moovHint').className = op === 12 ? 'hint' : 'hint hide';
      check();
    });
  });
  // "76 12 34 56": the digits in pairs as they are typed.
  $('phone').addEventListener('input', function () {
    var d = $('phone').value.replace(/\D/g, '').slice(0, 8);
    $('phone').value = (d.match(/.{1,2}/g) || []).join(' ');
    check();
  });
  $('otp').addEventListener('input', check);
  function follow() {
    var tries = 0;
    polling = setInterval(function () {
      tries++;
      fetch(api + '/result').then(function (r) { return r.json(); }).then(function (d) {
        if (d.status === 'completed') { clearInterval(polling); $('form').className = 'hide'; show('✓ Paiement réussi : ' + fcfa(amount), 'ok'); }
        else if (d.status === 'failed' || d.status === 'closed') { clearInterval(polling); show(d.message || 'Paiement non abouti.', 'err'); $('pay').disabled = false; }
        else if (tries > 40) { clearInterval(polling); show('Toujours en attente. Validez sur votre téléphone ; le caissier verra le paiement dès qu\'il est confirmé.', 'wait'); }
      }).catch(function () {});
    }, 4000);
  }
  $('pay').addEventListener('click', function () {
    $('pay').disabled = true;
    show('Envoi…', 'wait');
    fetch(api + '/pay', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ operatorId: op, phone: $('phone').value, otp: $('otp').value })
    }).then(function (r) { return r.json(); }).then(function (d) {
      if (d.status === 'pending') { show(d.message || 'Validez sur votre téléphone…', 'wait'); follow(); }
      else if (d.status === 'completed') { $('form').className = 'hide'; show('✓ Paiement réussi : ' + fcfa(amount), 'ok'); }
      else { show(d.message || d.error || 'Paiement refusé.', 'err'); $('pay').disabled = false; }
    }).catch(function () { show('Connexion impossible. Réessayez.', 'err'); $('pay').disabled = false; });
  });
  load();
})();
</script>
</body>
</html>
""";
}
