// Paddockside shopfront: the phone menu, and the enquiry form (sent to /api/enquiry, which makes it a sales lead and texts us).
(function () {
  var toggle = document.querySelector('.menu-toggle');
  var nav = document.getElementById('site-nav');
  if (toggle && nav) {
    toggle.addEventListener('click', function () {
      var open = nav.classList.toggle('is-open');
      toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
      toggle.textContent = open ? 'Close' : 'Menu';
    });
    nav.addEventListener('click', function (e) {
      if (e.target.closest('a')) { nav.classList.remove('is-open'); toggle.setAttribute('aria-expanded', 'false'); toggle.textContent = 'Menu'; }
    });
  }

  var form = document.getElementById('enquiry');
  if (!form) return;
  var error = document.getElementById('enquiry-error');
  var done = document.getElementById('enquiry-done');
  var button = form.querySelector('button[type=submit]');

  function fail(message, field) {
    error.textContent = message;
    error.hidden = false;
    if (field) field.focus();
  }

  form.addEventListener('submit', function (e) {
    e.preventDefault();
    error.hidden = true;
    var data = Object.fromEntries(new FormData(form).entries());
    if (!data.name.trim()) return fail('Add your name, so we know who to reply to.', form.elements.name);
    if (!/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(data.email.trim())) return fail('Add an email address we can reply to.', form.elements.email);

    button.disabled = true;
    button.textContent = 'Sending…';
    fetch('/api/enquiry', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Paddockside-Request': '1' },
      body: JSON.stringify(data)
    }).then(function (response) {
      if (response.ok) {
        form.querySelectorAll('.form__row, .form__pair, button').forEach(function (el) { el.hidden = true; });
        done.hidden = false;
        done.focus && done.setAttribute('tabindex', '-1');
        done.focus();
        return;
      }
      return response.json().catch(function () { return {}; }).then(function (body) {
        fail(body.title || 'Your enquiry didn\'t send. Try again in a minute.');
      });
    }).catch(function () {
      fail('Your enquiry didn\'t send. Check your connection and try again.');
    }).finally(function () {
      button.disabled = false;
      button.textContent = 'Send enquiry';
    });
  });
})();

// Videos: each poster is a link to its file, opened here as large as the screen allows.
(function () {
  var player = document.getElementById('player');
  if (!player || !player.showModal) return;
  var video = player.querySelector('video');
  document.addEventListener('click', function (e) {
    var link = e.target.closest('a[data-film]');
    if (!link || e.ctrlKey || e.metaKey || e.shiftKey) return;
    e.preventDefault();
    var src = link.getAttribute('href');
    video.poster = src.replace('.mp4', '.jpg');
    video.src = src;
    player.classList.toggle('player--wide', src.indexOf('promo') > -1);
    player.showModal();
    var playing = video.play();
    if (playing) playing.catch(function () {}); // the controls are there if the browser won't start it
  });
  player.addEventListener('click', function (e) { if (e.target === player || e.target.closest('.player__close')) player.close(); });
  player.addEventListener('close', function () { video.pause(); video.removeAttribute('src'); video.load(); });
})();

// Online sign-up (4 Dec 2026): Start your free trial shows once it's open (Signup:Open), and Talk to us becomes the second choice.
(function () {
  var trial = document.getElementById('trial');
  if (!trial) return;
  fetch('/api/signup/open').then(function (r) { return r.ok ? r.json() : null; }).then(function (body) {
    if (!body || !body.open) return;
    trial.hidden = false;
    document.getElementById('soon').hidden = true;
    var temp = document.getElementById('temp');
    if (temp) temp.hidden = true;
    var talk = document.getElementById('talk');
    talk.textContent = 'Or talk to us first';
    talk.classList.add('btn--outline');
  }).catch(function () {});
})();
