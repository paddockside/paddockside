// Paddockside sign-up (4 Dec 2026): choose a plan, then on to Stripe's checkout for the card. /api/signup returns its address.
(function () {
  var form = document.getElementById('signup');
  if (!form) return;
  var error = document.getElementById('signup-error');
  var summary = document.getElementById('signup-summary');
  var button = form.querySelector('button[type=submit]');
  var prices = { small: [59, 590], medium: [89, 890], large: [129, 1290] };

  var wanted = new URLSearchParams(location.search).get('plan');
  if (wanted && prices[wanted]) form.elements.plan.value = wanted;

  function money(n) { return '$' + n.toLocaleString('en-AU'); }

  function update() {
    var yearly = form.elements.billing.value === 'yearly';
    form.querySelectorAll('.choice__price[data-monthly]').forEach(function (el) { el.textContent = yearly ? el.dataset.yearly : el.dataset.monthly; });
    var trialEnds = new Date(Date.now() + 30 * 86400000).toLocaleDateString('en-AU', { day: 'numeric', month: 'long', year: 'numeric' });
    var p = prices[form.elements.plan.value];
    summary.textContent = 'Free until ' + trialEnds + ', then ' + (yearly ? money(p[1]) + ' a year' : money(p[0]) + ' a month') + ', plus GST.';
  }

  form.addEventListener('change', update);
  update();

  function fail(message, field) {
    error.textContent = message;
    error.hidden = false;
    if (field) field.focus();
  }

  form.addEventListener('submit', function (e) {
    e.preventDefault();
    error.hidden = true;
    var data = Object.fromEntries(new FormData(form).entries());
    if (!data.business.trim()) return fail('Type your business\'s name.', form.elements.business);
    if (!data.name.trim()) return fail('Type your name.', form.elements.name);
    if (!/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(data.email.trim())) return fail('Type an email address we can send your invitation to.', form.elements.email);

    button.disabled = true;
    button.textContent = 'Opening payment…';
    fetch('/api/signup', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Paddockside-Request': '1' },
      body: JSON.stringify(data)
    }).then(function (response) {
      return response.json().catch(function () { return {}; }).then(function (body) {
        if (response.ok && body.url) { location.href = body.url; return; }
        fail(body.title || 'Signing up didn\'t start. Try again in a minute.');
        button.disabled = false;
        button.textContent = 'Continue to payment';
      });
    }).catch(function () {
      fail('Signing up didn\'t start. Check your connection and try again.');
      button.disabled = false;
      button.textContent = 'Continue to payment';
    });
  });
})();
