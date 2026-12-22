(() => {
  let previewUntil = 0;
  const identity = url => /^\/(?:video\/(BV[A-Za-z0-9]{10}|av\d{1,18})|bangumi\/play\/((?:ep|ss)\d{1,18}))\/?$/.exec(url.pathname)?.slice(1).find(Boolean);
  const metadata = selector => document.querySelector(selector)?.content?.trim() ?? '';
  const text = (value, limit) => (value  ?? '').replace(/[\u0000-\u001f\u007f]/g, ' ').trim().slice(0, limit);
  // Only read the card actually clicked, never enumerate recommendations.
  function clickedCard(event){
    if(!event.isTrusted || event.button>1 || !/(^|\.)bilibili\.com$/i.test(location.hostname))return;
    const anchor=event.target?.closest?.('a[href]');
    if(!anchor)return;
    let url;
    try{url=new URL(anchor.href);}catch{return;}
    const room=url.origin==='https://live.bilibili.com' && /^\/(?:blanc\/)?([0-9]{1,18})\/?$/.exec(url.pathname);
    if(!room && !/^https:\/\/(?:(?:www|m)\.)?bilibili\.com$/.test(url.origin))return;
    const key=room?'live:'+room[1]:/^\/video\/(BV[A-Za-z0-9]{10})\/?$/.exec(url.pathname)?.[1];
    if(!key)return;
    const card=anchor.closest('.bili-video-card,.video-page-card-small,.video-card,.video-item');
    const heading=card?.querySelector('.bili-video-card__info--tit,.title,h3');
    const title=text(heading?.title || heading?.textContent || anchor.title ||
      anchor.querySelector('img[alt]')?.alt || anchor.innerText,250);
    if(title.length>=3)chrome.runtime.sendMessage({type:'aict-card-title',key,title}).catch(()=>{});
  }
  addEventListener('click',clickedCard,true);
  addEventListener('auxclick',clickedCard,true);
  const visible = node => {
    const box = node.getBoundingClientRect();
    return box.width >= 180 && box.height >= 100 && box.right > 0 && box.bottom > 0 && box.left < innerWidth && box.top < innerHeight;
  };
  const playing = (fullscreen = null, minimumReadyState = 2) =>
    Array.from(document.querySelectorAll('video')).some(player =>
      (!fullscreen || fullscreen.contains(player)) && visible(player) &&
      player.readyState >= minimumReadyState && !player.paused && !player.ended && !player.seeking);
  const listing = () => location.hostname === 'search.bilibili.com'
    || (location.hostname === 'space.bilibili.com' && /(?:^|\/)favlist(?:\/|$)/i.test(location.pathname));
  function pausePreview(player) {
    if (Date.now() < previewUntil && listing() && player instanceof HTMLVideoElement && !player.paused) player.pause();
  }
  addEventListener('play', event => pausePreview(event.target), true);
  chrome.runtime.onMessage.addListener((message, sender, reply) => {
    if (sender.id !== chrome.runtime.id) return;
    if (message?.type === 'aict-review-metadata') {
      const ogUrl=metadata('meta[property="og:url"]');
      const canonical = document.querySelector('link[rel="canonical"]')?.href || ogUrl;
      if(!canonical)return reply(null);
      let address;
      try { address = new URL(canonical,location.href).href; } catch { return reply(null); }
      // The worker verifies that both the current address and canonical
      // address identify the requested video before accepting its metadata.
      const title = text(metadata('meta[property="og:title"]') ||
        (document.readyState==='complete'?document.title:''),250);
      const tags = text(metadata('meta[name="keywords"]'),800)
        .split(/[,，]/).map(tag=>text(tag,60)).filter(Boolean).slice(0,20);
      return reply({address:location.href,canonical:address,ogUrl,title,tags});
    }
    if (message?.type === 'aict-study-playback') {
      const address = new URL(location.href);
      address.hash = '';
      const showingAd = document.querySelector('#movie_player.ad-showing, #movie_player.ad-interrupting');
      return reply(address.href === message.url && document.visibilityState === 'visible' && !showingAd &&
        playing(document.fullscreenElement, 3));
    }
    if (message?.type === 'aict-live-playback') {
      const room = location.hostname === 'live.bilibili.com' && /^\/(?:blanc\/)?(\d{1,18})\/?$/.exec(location.pathname);
      return reply(room && document.visibilityState === 'visible' && playing(document.fullscreenElement) ? room[1] : null);
    }
    if (message?.type !== 'aict-focus-snapshot') return;
    previewUntil = message.suppressPreview ? Math.min(Date.now() + 3500, Date.parse(message.endsUtc)) : 0;
    if (listing() && previewUntil) for (const player of document.querySelectorAll('video')) pausePreview(player);
    if (document.visibilityState !== 'visible') return reply(null);
    const key = identity(new URL(location.href));
    if (!key) return reply(null);
    // The previous video's page metadata can remain visible during navigation.
    let same = false;
    try {
      const canonical = new URL(metadata('meta[property="og:url"]'));
      same = canonical.hostname === location.hostname && identity(canonical) === key;
    } catch {}
    const rawTitle = same ? metadata('meta[property="og:title"]')
      .replace(/[_\-\s]*哔哩哔哩(?:_bilibili)?$/i, '') : '';
    const description = same ? metadata('meta[property="og:description"]') || metadata('meta[name="description"]') : '';
    const tags = same ? [...new Set(Array.from(document.querySelectorAll('.tag-panel a,.tag-link,.video-tag-container a,a.tag-item'), el => el.textContent.trim()))].slice(0, 12).join(' ') : '';
    reply({key,title:text(rawTitle,250),description:text(description,500),tags:text(tags,240),playing:playing()});
  });
})();
