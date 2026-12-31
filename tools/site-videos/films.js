// The videos themselves: what's on each phone, what's tapped when, and the words. Times are seconds.
import { HORSE, RACE, LUNCH, UPDATE } from './mock.js';

const cubic = x => { x = Math.min(1, Math.max(0, x)); return 1 - (1 - x) ** 3; };
const WORDS = "Worked 800m in 49 this morning and pulled up bright. See you Saturday.";
const upright = { w: 540, h: 960, dpr: 2, rail: 836 };
/** Phone in an upright video: rises in, then stays put. */
const standing = (t0 = 0, t1 = 99) => t => t < t0 || t >= t1 ? null : { x: 42, y: 206, k: 1.1 };
const top = { left: '44px', top: '46px', right: '30px', fontSize: '66px' };

/** Lunch so far, for the time-lapse. */
const lunch = (coming, maybe, no, waiting, opened) => ({ added: true, invited: true, answers: { coming, maybe, no, waiting, opened } });
const LUNCH_DAYS = [lunch(11, 3, 1, 0, 24), lunch(26, 5, 4, 0, 47), lunch(40, 5, 7, 4, 59)];
const lunchReady = { text: 'Invited (', in: 'h2' };

const walkthrough = (seconds, poster, make) => ({ ...upright, seconds, poster, make });

/** Both promos are the same scenes; the upright one is quicker and stacks the words over the phone. */
function promo(wide, at) {
    const [ask, tell, tap, reply, count, finish, seconds] = at;
    const say = wide ? { left: '80px', top: '132px', width: '720px', fontSize: '130px' } : { left: '44px', top: '46px', right: '20px', fontSize: '76px' };
    const big = wide ? { left: '80px', top: '150px', fontSize: '196px' } : { left: '44px', top: '300px', fontSize: '114px' };
    // Phones run along the rail: in from the right, out to the left.
    const run = (t0, t1) => t => {
        if (t < t0 || t > t1 + .34) return null;
        const into = 1 - cubic((t - t0) / .5), gone = Math.max(0, (t - t1) / .34) ** 2;
        return wide ? { x: 800 + into * 560 - gone * 1300, y: 34, k: 1.02, z: t > t1 ? 1 : 2 } : { x: 42 + into * 560 - gone * 620, y: 226, k: 1.1, z: t > t1 ? 1 : 2 };
    };
    return {
        ...(wide ? { w: 1280, h: 720, dpr: 1.5, rail: 640 } : upright), pace: wide ? 260 : 200, seconds, poster: wide ? tap - .7 : tap - .5,
        async make(f) {
            await Promise.all([
                f.phone('update', { url: `/horses/${HORSE}/update?event=${RACE}`, ready: 'trix-editor', h: wide ? 660 : 672, at: run(tell, tap) }),
                f.phone('owner', { url: `/my/events/${RACE}#item-${UPDATE}`, ready: { text: '2', in: 'fieldset button' }, h: wide ? 660 : 672, at: run(tap, reply) }),
                f.phone('home', { url: '/today', ready: { text: 'No reply needed' }, h: wide ? 660 : 672, at: run(reply, count) }),
                ...LUNCH_DAYS.map((state, i) => f.phone(`lunch${i}`, { url: `/social/${LUNCH}`, ready: lunchReady, state, h: wide ? 660 : 672,
                    at: t => { const step = (finish - count) / 3.4, n = Math.min(2, Math.floor((t - count) / step)); return n === i ? run(count, finish)(t) : null; } }))]);
            await f.photo(f.find('update', 'input[accept="image/*"]'));
            await f.wait('update', { text: 'Ready', in: 'span' });
            await scrollTo('home', { text: 'Waiting for you', in: 'h2' }, 70);
            await scrollTo('owner', `#item-${UPDATE}`, 30);

            f.words(-1, ask, '38 owners.\nOne runner.', big);
            f.words(ask, tell, 'Who’s been\ntold?', big);
            f.words(tell, tap, wide ? 'Tell them all\nfrom your\nphone.' : 'Tell them all\nfrom your phone.', say);
            f.words(tap, reply, wide ? 'They answer\nin one tap.' : 'They answer\nin one tap.', say);
            f.words(reply, count, 'Every reply\nin one place.', say);
            f.words(count, finish, wide ? 'The stable\nlunch counts\nitself.' : 'The stable lunch\ncounts itself.', say);

            const long = tap - tell;
            f.type(tell + .45, long * .34, 'update', 'trix-editor', WORDS);
            f.tap(tell + long * .58, 'update', { text: 'Send to 38 owners' }, { text: 'Send now' });
            f.tap(tell + long * .76, 'update', { text: 'Send now' }, { text: 'Sent to 38 owners', in: 'h2' });
            f.tap(tap + (reply - tap) * .5, 'owner', { text: '2', in: 'fieldset button' }, { text: 'Your answer: 2', in: 'p' });
            f.tap(reply + (count - reply) * .55, 'home', { text: 'No reply needed', nth: 1 }, { text: 'Set aside', in: 'span' });
            f.end(finish, wide ? 'Every owner in the loop.\nEvery reply answered.' : 'Every owner\nin the loop.\nEvery reply\nanswered.');

            async function scrollTo(name, what, gap) {
                const e = f.find(name, what), view = e.ownerDocument.defaultView;
                view.scrollTo({ top: view.scrollY + e.getBoundingClientRect().top - gap, behavior: 'instant' });
            }
        }
    };
}

export const films = {
    'send-an-update': walkthrough(20.5, 9.6, async f => {
        await f.phone('a', { url: `/events/${RACE}`, ready: { text: 'Send update' }, at: standing() });
        f.words(-1, 2.6, 'Saturday’s runner.\n38 owners to tell.', top);
        f.tap(2.4, 'a', { text: 'Send update' }, 'trix-editor');
        f.words(2.6, 5.2, 'Add a photo.', top);
        f.tap(3.9, 'a', { text: 'Photo', in: 'label' }, { text: 'Ready', in: 'span' }, () => f.photo(f.find('a', 'input[accept="image/*"]')));
        f.words(5.2, 9.9, 'Write a line\nor two.', top);
        f.type(5.6, 3.6, 'a', 'trix-editor', WORDS);
        f.words(9.9, 14.4, 'Check who gets it,\nand how.', top);
        f.tap(10.4, 'a', { text: 'Send to 38 owners' }, { text: 'Send now' });
        f.tap(12.1, 'a', 'details summary');
        f.tap(14.2, 'a', { text: 'Send now' }, { text: 'Sent to 38 owners', in: 'h2' });
        f.words(14.4, 18, 'Sent. Their replies\ncome back here.', top);
        f.end(18, 'Every owner\nin the loop.');
    }),
    'answer-replies': walkthrough(22, 2.7, async f => {
        await f.phone('a', { url: '/today', ready: { text: 'No reply needed' }, state: { reply: true }, at: standing() });
        f.words(-1, 3.1, 'Two owners\nhave written in.', top);
        f.scroll(.9, 1, 'a', { text: 'Waiting for you', in: 'h2' }, .1);
        f.words(3.1, 6.3, 'Just a thank you?\nOne tap clears it.', top);
        f.tap(4.4, 'a', { text: 'No reply needed', nth: 1 }, { text: 'Set aside', in: 'span' });
        f.words(6.3, 9, 'A question?\nOpen it.', top);
        f.tap(7.3, 'a', { text: 'Reply', in: 'a' }, { text: 'Reply to Jordan' });
        f.scroll(7.8, .8, 'a', { text: 'Can I bring', in: 'article *' }, .3);
        f.words(9, 15, 'Answer on the spot.\nOnly Jordan gets it.', top);
        f.tap(9.6, 'a', { text: 'Reply to Jordan' }, 'form trix-editor');
        f.scroll(9.8, .7, 'a', 'form trix-editor', .36);
        f.type(10.6, 2.6, 'a', 'form trix-editor', 'Of course. I’ve added a ticket for him.');
        f.tap(14.2, 'a', { text: 'Send reply' }, { text: 'Of course. I', in: 'article *' });
        f.scroll(14.6, .7, 'a', { text: 'Of course. I', in: 'article *' }, .34);
        f.words(15, 19.4, 'Nothing waiting.\nNothing missed.', top);
        f.tap(16.2, 'a', { text: 'Home', in: 'nav a' }, { text: 'You’re up to date'.replace('’', "'"), in: 'p' });
        f.scroll(16.6, .8, 'a', { text: 'Waiting for you', in: 'h2' }, .12);
        f.end(19.4, 'Every reply\nanswered.');
    }),
    'what-owners-see': walkthrough(22.5, 9.2, async f => {
        await f.phone('a', { url: '/my/horses', ready: { text: 'Stable lunch', in: 'a' }, at: standing() });
        f.words(-1, 3.2, 'Owners open a link.\nNo app needed.', top);
        f.scroll(1.3, 1.2, 'a', { text: 'Latest', in: 'h2' }, .3);
        f.tap(3, 'a', { text: 'Tickets for Saturday', in: 'a', anywhere: true }, { text: '2', in: 'fieldset button' });
        f.words(3.2, 6.4, 'Every update,\nwith the photos.', top);
        f.scroll(3.3, 1.6, 'a', { text: 'Trackwork this', in: 'span' }, .12);
        f.words(6.4, 10.4, 'Tickets?\nOne tap.', top);
        f.scroll(6.4, .8, 'a', `#item-${UPDATE}`, .06);
        f.tap(8.4, 'a', { text: '2', in: 'fieldset button' }, { text: 'Your answer: 2', in: 'p' });
        f.words(10.4, 19.8, 'The stable lunch?\nJust as quick.', top);
        f.tap(10.6, 'a', { text: 'My horses', in: 'nav.fixed a' }, { text: 'Stable lunch', in: 'a' });
        f.scroll(10.8, .7, 'a', { text: 'Invitations', in: 'h2' }, .2);
        f.tap(12.4, 'a', { text: 'Stable lunch', in: 'a' }, { text: "I'll come", in: 'label' });
        f.scroll(12.6, .9, 'a', { text: 'Can you come?', in: 'legend' }, .12);
        f.tap(14.4, 'a', { text: "I'll come", in: 'label' }, '#my-places');
        f.scroll(14.8, .8, 'a', '#my-places', .3);
        f.tap(16.3, 'a', '#my-places', null, e => { e.value = '2'; e.dispatchEvent(new Event('change', { bubbles: true })); });
        f.tap(17.7, 'a', { text: 'Send my reply' }, { text: 'Thank you', in: 'p' });
        f.scroll(17.9, .5, 'a', { text: 'Thank you', in: 'p' }, .5);
        f.end(19.8, 'A portal,\nnot another app.');
    }),
    'the-stable-lunch': walkthrough(21.5, 17.6, async f => {
        const lapse = [13.6, 14.9, 16.2];
        await Promise.all([
            f.phone('a', { url: `/social/${LUNCH}`, ready: { text: 'Add people' }, at: standing(0, lapse[0]) }),
            ...LUNCH_DAYS.map((state, i) => f.phone(`day${i}`, { url: `/social/${LUNCH}`, ready: lunchReady, state, at: standing(lapse[i], lapse[i + 1] ?? 99) }))]);
        f.words(-1, 2.6, 'The stable lunch.\n40 places.', top);
        f.scroll(1.2, .8, 'a', { text: 'Add people' }, .3);
        f.tap(2.4, 'a', { text: 'Add people' }, '#add-search');
        f.words(2.6, 6.9, 'Choose a list.', top);
        f.scroll(2.6, .7, 'a', { text: 'Add people to invite', in: 'h3' }, .1);
        f.tap(4.2, 'a', { text: 'Current owners' }, { text: 'Current owners (list', in: 'li' });
        f.tap(5.7, 'a', { text: 'Add to the list' }, { text: 'Send invitations' });
        f.words(6.9, 11.4, 'Send the invitation.\n62 people, once.', top);
        f.scroll(6, .7, 'a', { text: 'Send invitations' }, .4);
        f.tap(7.6, 'a', { text: 'Send invitations' }, { text: 'Send to 62' });
        f.tap(10.7, 'a', { text: 'Send to 62' }, lunchReady);
        f.scroll(10.8, .6, 'a', 0);
        f.words(11.4, 16.2, 'Guests tap to reply.\nThe places fill.', top);
        f.words(16.2, 19, 'Full? A waiting list\nstarts by itself.', top);
        f.end(19, 'Less counting.\nMore lunch.');
    }),
    'promo': promo(true, [2, 3.6, 9, 12.4, 16, 20, 24]),
    'promo-upright': promo(false, [1.5, 2.7, 6.7, 8.9, 11, 13.2, 16])
};
