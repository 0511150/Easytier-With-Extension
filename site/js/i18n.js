// Bilingual i18n helper — English is the default language, with instant live switching.
(function () {
  const LANG_KEY = 'et_ext_demo_lang_v1';
  let currentLang = 'en';
  try {
    const saved = localStorage.getItem(LANG_KEY);
    if (saved === 'en' || saved === 'zh') currentLang = saved;
  } catch (_) {}

  const listeners = new Set();

  function getLang() {
    return currentLang;
  }

  function isEn() {
    return currentLang === 'en';
  }

  function t(en, zh) {
    return currentLang === 'en' ? en : zh;
  }

  function setLang(lang) {
    const next = lang === 'zh' ? 'zh' : 'en';
    if (next === currentLang) return;
    currentLang = next;
    try {
      localStorage.setItem(LANG_KEY, next);
    } catch (_) {}
    document.documentElement.lang = next === 'en' ? 'en' : 'zh-CN';
    document.title = next === 'en'
      ? 'EasyTier with Extension — Live Interactive UI Demo'
      : 'EasyTier with Extension — 在线 UI 动态体验';
    for (const fn of listeners) {
      try { fn(next); } catch (_) {}
    }
  }

  function onLangChange(fn) {
    listeners.add(fn);
    return () => listeners.delete(fn);
  }

  document.documentElement.lang = currentLang === 'en' ? 'en' : 'zh-CN';
  window.ETI18n = { getLang, isEn, t, setLang, onLangChange };
})();
