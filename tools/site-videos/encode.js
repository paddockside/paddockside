// Frames to an MP4, with Chrome's own H.264 encoder, so there's nothing to install. The file's index goes first, so a
// video starts playing before it has all arrived.
const FPS = 30, SCALE = 30000, TICK = SCALE / FPS;
const u32 = n => [n >>> 24 & 255, n >>> 16 & 255, n >>> 8 & 255, n & 255], u16 = n => [n >>> 8 & 255, n & 255], str = s => [...s].map(c => c.charCodeAt(0));
const box = (type, ...parts) => { const body = parts.flat(); return [...u32(body.length + 8), ...str(type), ...body]; };
const full = (type, flags, ...parts) => box(type, [0, ...u32(flags).slice(1)], ...parts);
const zeros = n => new Array(n).fill(0);
const matrix = [0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000].flatMap(u32);

function header({ w, h, config, sizes, keys, offset }) {
    const ticks = sizes.length * TICK;
    const avc1 = box('avc1', zeros(6), u16(1), zeros(16), u16(w), u16(h), u32(0x480000), u32(0x480000), u32(0), u16(1), zeros(32), u16(24), [255, 255], box('avcC', [...config]),
        box('colr', str('nclx'), u16(1), u16(1), u16(1), [0]));
    const stbl = box('stbl', full('stsd', 0, u32(1), avc1), full('stts', 0, u32(1), u32(sizes.length), u32(TICK)), full('stss', 0, u32(keys.length), keys.flatMap(k => u32(k + 1))),
        full('stsc', 0, u32(1), u32(1), u32(sizes.length), u32(1)), full('stsz', 0, u32(0), u32(sizes.length), sizes.flatMap(u32)), full('stco', 0, u32(1), u32(offset)));
    const minf = box('minf', full('vmhd', 1, zeros(8)), box('dinf', full('dref', 0, u32(1), full('url ', 1))), stbl);
    const mdia = box('mdia', full('mdhd', 0, u32(0), u32(0), u32(SCALE), u32(ticks), u16(0x55c4), u16(0)), full('hdlr', 0, u32(0), str('vide'), zeros(12), str('Video'), [0]), minf);
    const trak = box('trak', full('tkhd', 3, u32(0), u32(0), u32(1), u32(0), u32(ticks), zeros(8), u16(0), u16(0), u16(0), u16(0), matrix, u32(w * 65536), u32(h * 65536)), mdia);
    const moov = box('moov', full('mvhd', 0, u32(0), u32(0), u32(SCALE), u32(ticks), u32(0x10000), u16(0x100), zeros(10), matrix, zeros(24), u32(2)), trak);
    return [...box('ftyp', str('isom'), u32(512), str('isomiso2avc1mp41')), ...moov];
}

window.encode = async ({ name, frames, w, h }) => {
    const chunks = [], keys = [];
    let config = null, failed = null;
    const encoder = new VideoEncoder({
        output: (chunk, meta) => {
            if (meta?.decoderConfig?.description) config ??= new Uint8Array(meta.decoderConfig.description);
            if (chunk.type === 'key') keys.push(chunks.length);
            const data = new Uint8Array(chunk.byteLength); chunk.copyTo(data); chunks.push(data);
        },
        error: e => { failed = e; }
    });
    encoder.configure({ codec: 'avc1.640028', width: w, height: h, bitrate: 2_600_000, framerate: FPS, bitrateMode: 'variable', latencyMode: 'quality', hardwareAcceleration: 'prefer-software', avc: { format: 'avc' } });
    for (let i = 0; i < frames; i++) {
        const picture = await createImageBitmap(await (await fetch(`/shot/${name}-${i}`)).blob());
        const frame = new VideoFrame(picture, { timestamp: Math.round(i * 1e6 / FPS), duration: Math.round(1e6 / FPS) });
        encoder.encode(frame, { keyFrame: i % (FPS * 4) === 0 });
        frame.close(); picture.close();
        while (encoder.encodeQueueSize > 8) await new Promise(r => setTimeout(r, 5));
        if (failed) throw failed;
    }
    await encoder.flush();
    if (failed) throw failed;
    if (chunks.length !== frames || !config) throw new Error(`${chunks.length} of ${frames} frames came out`);
    const sizes = chunks.map(c => c.length), total = sizes.reduce((a, b) => a + b, 0);
    const length = header({ w, h, config, sizes, keys, offset: 0 }).length;
    const head = header({ w, h, config, sizes, keys, offset: length + 8 });
    const saved = await fetch(`/made/${name}`, { method: 'POST', body: new Blob([new Uint8Array(head), new Uint8Array([...u32(total + 8), ...str('mdat')]), ...chunks]) });
    if (!saved.ok) throw new Error('The video was not kept');
};
