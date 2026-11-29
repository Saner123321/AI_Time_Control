(() => {
  let previewUntil = 0;
  const identity = url => /^\/(?:video\/(BV[A-Za-z0-9]{10}|av\d{1,18})|bangumi\/play\/((?:ep|ss)\d{1,18}))\/?$/.exec(url.pathname)?.slice(1).find(Boolean);
  const metadata = selector => document.querySelector(selector)?.content?.trim() ?? '';
  const text = (value, limit) => (value  ?? '').replace(/[\u0000-\u001f\u007f]/g, ' ').trim().slice(0, limit);
  const visible = node => {
    const box = node.getBoundingClientRect();
    return box.width >= 180 && box.height >= 100 && box.right > 0 && box.bottom > 0 && box.left < innerWidth && box.top < innerHeight;
  };
  const listing = () => location.hostname === 'search.bilibili.com'
    || (location.hostname === 'space.bilibili.com' && /(?:^|\/)favlist(?:\/|$)/i.test(location.pathname));
  function pausePreview(player) {
    if (Date.now() < previewUntil && listing() && player instanceof HTMLVideoElement && !player.paused) player.pause();
  }
  addEventListener('play', event => pausePreview(event.target), true);
  chrome.runtime.onMessage.addListener((message, sender, reply) => {
    if (sender.id !== chrome.runtime.id || message?.type !== 'aict-focus-snapshot') return;
    previewUntil = message.suppressPreview ? Math.min(Date.now() + 3500, Date.parse(message.endsUtc)) : 0;
    if (listing() && previewUntil) for (const player of document.querySelectorAll('video')) pausePreview(player);
    if (document.visibilityState !== 'visible') return reply(null);
    const key = identity(new URL(location.href));
    if (!key) return reply(null);
    const rawTitle = (document.querySelector('h1.video-title,h1')?.textContent || document.title)
      .replace(/[_\-\s]*哔哩哔哩(?:_bilibili)?$/i, '');
    // OG fields can lag behind an SPA navigation. Bind them to the current video.
    let same = false;
    try { same = identity(new URL(metadata('meta[property="og:url"]'))) === key; } catch {}
    const description = same ? metadata('meta[property="og:description"]') || metadata('meta[name="description"]') : '';
    const tags = [...new Set(Array.from(document.querySelectorAll('.tag-panel a,.tag-link,.video-tag-container a,a.tag-item'), el => el.textContent.trim()))].slice(0, 12).join(' ');
    const playing = Array.from(document.querySelectorAll('video')).some(player => visible(player) && player.readyState >= 2 && !player.paused && !player.ended && !player.seeking);
    reply({key,title:text(rawTitle,250),description:text(description,500),tags:text(tags,240),playing});
  });
})();
