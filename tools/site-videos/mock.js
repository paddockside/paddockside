// Made-up data for the site's videos. Nobody here is real: the app's own screens ask for it through api(), never a server.
const id = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
export const HORSE = id(1), RACE = id(2), LUNCH = id(3), PHOTO = id(4), ASK = id(5), UPDATE = id(6), LIST = id(7), QUIET = id(8), GENERAL = id(9);
const TENANT = 'Your Syndicate';

const FIRST = 'Jordan Casey Sam Alex Robin Morgan Taylor Jamie Kerry Lee Pat Chris Ashley Drew Frankie Charlie'.split(' ');
const LAST = 'Hale Lin Ortega Brandt Whitlam Nair Doyle Fenwick'.split(' ');
export const people = Array.from({ length: 62 }, (_, i) => ({ id: id(100 + i), name: `${FIRST[i % 16]} ${LAST[(i + Math.floor(i / 16)) % 8]}` }));
const email = p => `${p.name.toLowerCase().replace(' ', '.')}@example.com`;
const owners = people.slice(0, 38);

const step = (label, state) => ({ label, state, detail: null, clientVisible: true });
const steps = [step('Nominated', 'Done'), step('Accepted', 'Current'), step('Owners tickets', 'ToCome'), step('Result', 'ToCome')];
const race = { id: RACE, type: 'Race start', title: 'Randwick, Race 6', keyDate: 'Saturday, 3:05 pm', status: 'Open', steps, lastActivity: 'Accepted, barrier 4', unread: 0 };

const message = more => ({
    kind: 'Message', scope: 'Owners', title: null, author: 'Kate', step: null, source: null, fields: [], correction: null, audience: null, replies: [], recipients: [],
    media: [], ...more
});
const wrote = s => message({
    id: ASK, scope: 'Internal', at: 'Today, 7:42 am', title: 'Saturday', body: 'Can I bring my brother on Saturday? He has never been to the races.', author: 'Jordan Hale', channel: 'Email',
    canReplyToSender: true, awaitingReply: !s.answered
});
// A private reply is a message of its own, to that one person, newest first.
const replied = s => message({ id: id(60), scope: 'NamedParties', at: 'Today, 9:41 am', title: 'Re: Saturday', body: s.answered, audience: 'Named owners (1)', recipients: [{ name: 'Jordan Hale', channel: 'Email', status: 'Sent', note: null }] });
const accepted = message({
    id: UPDATE, at: 'Yesterday, 9:20 am', title: 'Accepted', step: 'Accepted', audience: 'Owners (38)', body: 'She is in, and has drawn barrier 4. Second up, and she looks a picture.',
    recipients: owners.map((o, i) => ({ name: o.name, channel: 'Email', status: i < 31 ? 'Opened' : 'Delivered', note: null }))
});

const homeWaiting = {
    jordan: { title: 'Jordan Hale on Sundown Ridge', summary: 'Can I bring my brother on Saturday? He has never been to the races.', when: 'Today, 7:42 am', path: `events/${RACE}`, fresh: true, mine: true, key: 'jordan' },
    casey: { title: 'Casey Lin on Sundown Ridge', summary: 'Barrier 4, wonderful news. Thank you!', when: 'Today, 7:15 am', path: `events/${RACE}`, fresh: true, mine: true, key: 'casey' }
};

function social(s) {
    const n = s.answers ?? { coming: 0, maybe: 0, no: 0, waiting: 0 };
    const listed = s.added ? people : [];
    const status = i => !s.invited ? 'Invited' : i < n.coming ? 'Coming' : i < n.coming + n.waiting ? 'Waiting' : i < n.coming + n.waiting + n.maybe ? 'Maybe'
        : i < n.coming + n.waiting + n.maybe + n.no ? 'NotComing' : 'Invited';
    const label = { Invited: 'Invited', Coming: 'Coming', Waiting: 'Waiting list', Maybe: 'Maybe', NotComing: "Can't come" };
    const attendees = listed.map((p, i) => ({ partyId: p.id, name: p.name, email: email(p), status: status(i), statusLabel: label[status(i)], places: 1, note: null, answeredBy: null,
        updated: 'Today', unsent: !s.invited, cantEmail: null, delivery: s.invited ? 'Delivered' : null }));
    const count = v => attendees.filter(a => a.status === v && !a.unsent).length;
    return {
        event: { id: LUNCH, title: 'Stable lunch', kind: 'Lunch', kindLabel: 'Lunch', when: 'Sunday, 12:00 pm', date: '2027-01-17', venue: 'The stables', places: 40, coming: count('Coming'),
            invited: count('Invited'), waiting: count('Waiting'), status: 'Open', past: false, unsent: s.invited ? 0 : attendees.length },
        time: '12:00', endDate: null, notes: null, attendees, invitations: s.invited ? [{ mailoutId: id(50), subject: 'Stable lunch', sent: 'Today, 9:00 am', recipients: 62 }] : [],
        maybe: count('Maybe'), notComing: count('NotComing'), conversations: [], invitationsSent: s.answers ? 62 : 0, invitationsOpened: s.answers ? n.opened ?? 0 : 0
    };
}

const invitationWords = 'Join us at the stables for lunch. Meet the horses, meet the team, and bring someone with you.';
const inviteLine = { Invited: 'Waiting for your reply', Coming: "You're coming, 2 places" };
const invitation = s => ({
    event: { id: LUNCH, title: 'Stable lunch', kind: 'Lunch', when: 'Sunday, 12:00 pm', venue: 'The stables', answer: s.lunch ?? 'Invited', line: inviteLine[s.lunch ?? 'Invited'], canAnswer: true, needsAnswer: !s.lunch },
    places: s.lunch ? 2 : 1, mostPlaces: 4, note: null, message: invitationWords, full: false, emailed: true
});
const prompt = s => ({ kind: 'Count', question: 'How many tickets would you like?', answers: ['0', '1', '2', '3', '4'], mine: s.tickets ?? null });

const sampleEmail = `<body style="margin:0;font:16px/1.5 system-ui;color:#1C211E;background:#fff"><div style="background:#1F5C40;color:#fff;padding:20px;font-size:22px;font-weight:700">Stable lunch</div>
<div style="padding:20px"><p>Hi Jordan,</p><p>${invitationWords}</p><p><b>Sunday, 12:00 pm</b><br>The stables</p><p><b style="background:#1F5C40;color:#fff;border-radius:20px;padding:10px 16px">I'll come</b></p></div></body>`;

/** The answer to one call from one phone. s is that phone's own state, which its own taps change. */
export function api(s, method, path, body) {
    const [route] = path.split('?');
    const on = (m, r) => method === m && route === r;
    // Staff
    if (on('GET', '/api/auth/tenants')) return [];
    if (on('GET', '/api/auth/me') || on('GET', '/api/me')) return { email: 'kate@example.com', tenantName: TENANT, role: 'Manager' };
    if (on('GET', '/api/legal/staff') || on('GET', '/api/legal/owner')) return { needed: false, version: '1', versionLabel: '1', forBusiness: false, tenantName: TENANT };
    if (on('GET', '/api/inbound/counts')) return { pending: 0, placed: 0, ignored: 0, held: null, waiting: 0 };
    if (on('GET', '/api/inbound') || on('GET', '/api/account/phones')) return [];
    if (on('GET', '/api/account/usage/notice') || on('GET', '/api/account/billing')) return null;
    if (on('GET', '/api/today')) return {
        date: 'Thursday', today: [], tomorrow: [], undelivered: [], queue: { waiting: 0, oldest: null }, dormant: [], drafts: [], health: [],
        comingUp: [{ eventId: RACE, horseId: HORSE, horse: 'Sundown Ridge', type: 'Race start', title: 'Randwick, Race 6', time: '3:05 pm', stage: 'Accepted', steps, attention: [], day: 'Saturday' }]
    };
    if (on('GET', '/api/home')) return {
        mine: ['jordan', 'casey'].filter(k => !(s.cleared ?? []).includes(k)).map(k => homeWaiting[k]), others: 0, older: [], othersOlder: 0,
        lately: [{ title: 'Accepted: Sundown Ridge', detail: 'Sent to 38 owners', note: 'Yesterday, 9:20 am', path: `events/${RACE}` }], thisWeek: [], firstName: 'Kate', showGuide: false, canSetAside: true
    };
    if (on('POST', '/api/home/waiting/set-aside')) { s.cleared = [...(s.cleared ?? []), body.key]; return {}; }
    if (route === `/api/horses/${HORSE}`) return { id: HORSE, name: 'Sundown Ridge', sexAge: '4yo mare', pedigree: null, managed: true, managedSince: null, currentOwners: 38, nextKeyDate: null, inboxAddress: null };
    if (route === `/api/horses/${HORSE}/events`) return [race];
    if (on('GET', `/api/events/${RACE}`)) return {
        event: race, horseId: HORSE, horseName: 'Sundown Ridge', items: [...(s.answered ? [replied(s)] : []), ...(s.reply ? [wrote(s)] : []), accepted], stepOptions: [], owners, stepPrompts: {}, tickets: null,
        raceDay: { gate: null, dining: null, note: null }, factTemplates: [], factSources: [], closed: null
    };
    if (on('POST', `/api/items/${ASK}/reply-to-sender`)) { s.answered = body.body; s.cleared = [...(s.cleared ?? []), 'jordan']; return { id: id(60), to: 'Jordan Hale <jordan.hale@example.com>' }; }
    if (route === `/api/horses/${HORSE}/updates/options`) return {
        horse: 'Sundown Ridge', managed: true, owners,
        events: [{ id: RACE, title: 'Randwick, Race 6', when: 'Saturday', steps: ['Accepted'], stepPrompts: {} }, { id: GENERAL, title: 'General updates', when: '', steps: [], stepPrompts: {} }]
    };
    if (route === `/api/horses/${HORSE}/updates/recipients`) return { category: 'Race day', going: owners.map((o, i) => ({ partyId: o.id, name: o.name, how: i % 4 === 3 ? 'Email and text' : 'Email' })), leftOut: [], toConfirm: 0 };
    if (on('POST', `/api/horses/${HORSE}/uploads`)) return { id: id(70), partBytes: 8e6, parts: 1 };
    if (route.startsWith('/api/uploads/')) return {};
    if (on('POST', `/api/horses/${HORSE}/updates`)) return { recipients: 38, eventId: RACE };
    // Social
    if (on('GET', `/api/social/${LUNCH}`)) return social(s);
    if (on('GET', '/api/social/kinds')) return [{ code: 'Lunch', label: 'Lunch' }];
    if (on('GET', '/api/client-lists')) return [{ id: LIST, name: 'Current owners', count: 62 }, { id: id(71), name: 'Prospects', count: 118 }, { id: id(72), name: 'Trainers and vets', count: 14 }];
    if (route === '/api/clients') return people.map(p => ({ id: p.id, name: p.name, email: email(p), mobile: null, status: 'Client', horses: null, signedIn: true, emailBounced: false, lists: [] }));
    if (on('POST', `/api/social/${LUNCH}/attendees`)) { s.added = true; return { count: 62, already: 0, takenOff: 0 }; }
    if (on('GET', `/api/social/${LUNCH}/invitation`)) return { subject: "You're invited: Stable lunch", body: invitationWords, signature: 'Kate\nYour Syndicate', going: people.map(p => ({ partyId: p.id, name: p.name, email: email(p) })), leftOut: [], problem: null };
    if (route.endsWith('/sample')) return { html: sampleEmail };
    if (on('POST', `/api/social/${LUNCH}/invite`)) { s.invited = true; return { id: id(50), sending: 62 }; }
    // Owners
    if (on('GET', '/api/my/session')) return { name: 'Jordan Hale', email: 'jordan.hale@example.com', mobile: null, tenantName: TENANT, tenantLogoUrl: null, tenants: [{ id: id(80), name: TENANT, current: true }] };
    if (on('GET', '/api/my/horses')) return [
        { id: HORSE, name: 'Sundown Ridge', sexAge: '4yo mare', pedigree: '4yo mare', next: 'Saturday · Randwick, Race 6', lastUpdate: 'Updated today', unread: 1, statusShort: 'Racing' },
        { id: QUIET, name: 'Quiet Quarter', sexAge: '3yo gelding', pedigree: '3yo gelding', next: null, lastUpdate: 'Updated last week', unread: 0, statusShort: 'Spelling' }];
    if (on('GET', '/api/my/social')) return [invitation(s).event];
    if (on('GET', `/api/my/social/${LUNCH}`)) return invitation(s);
    if (on('POST', `/api/my/social/${LUNCH}/answer`)) { s.lunch = 'Coming'; return invitation(s); }
    if (on('GET', '/api/my/updates')) return [{ itemId: UPDATE, horseId: HORSE, horse: 'Sundown Ridge', eventId: RACE, event: 'Randwick, Race 6', kind: 'Message', title: 'Tickets for Saturday', summary: 'She worked beautifully this morning. How many tickets would you like?', at: 'Today, 9:20 am', unread: true }];
    if (on('GET', `/api/my/events/${RACE}`)) return {
        event: { ...race, unread: 1 }, horseId: HORSE, horse: 'Sundown Ridge', heading: 'Sundown Ridge races on Saturday', glanceTitle: 'Race day', glance: [{ label: 'Barrier', value: '4' }],
        share: { line: '5%', detail: 'Since March' }, earlier: [],
        items: [
            { id: UPDATE, kind: 'Message', at: 'Today, 9:20 am', title: 'Tickets for Saturday', body: 'She worked beautifully this morning. See you on course.', author: 'Kate', source: null, fields: [], corrected: null, replies: [], canReply: false, unread: true, mine: false, prompt: prompt(s) },
            { id: PHOTO, kind: 'Photos', at: 'Today, 6:30 am', title: 'Trackwork this morning', body: 'Worked 800m in 49 and pulled up bright.', author: 'Kate', source: null, fields: [], corrected: null, replies: [], canReply: false, unread: false, mine: false, media: [{ id: PHOTO, kind: 'Photo', contentType: 'image/jpeg', fileName: 'trackwork.jpg', length: 240000 }] }]
    };
    if (on('POST', `/api/my/items/${UPDATE}/answer`)) { s.tickets = body.value; return prompt(s); }
    if (method !== 'GET') return {};
    return undefined; // not one we know: the recorder says so
}
