/** Slovak UI strings of the AI assistant (chat, risk explanation, ticket draft). */
export const T = {
  disclaimer: 'Odpovede generuje AI (Google Gemini) a môžu obsahovať chyby. Asistent nič nemení, len odpovedá.',
  /** The chat goes to Google, an external processor. */
  privacy: 'Nepíšte do chatu osobné údaje.',
  chat: {
    open: 'AI asistent',
    close: 'Zavrieť asistenta',
    title: 'AI asistent',
    intro:
      'Odpoviem na otázky o vašich inštaláciách, ich výrobe, rizikách porúch, odporúčaniach údržby a servisných tiketoch.',
    newConversation: 'Nová konverzácia',
    messages: 'Konverzácia',
    you: 'Vy',
    assistant: 'Asistent',
    input: 'Správa pre asistenta',
    placeholder: 'Napíšte otázku…',
    hint: 'Enter odošle, Shift+Enter nový riadok.',
    counter: (length: number, max: number) => `${length} / ${max}`,
    send: 'Odoslať',
    typing: 'Píšem…',
  },
  risk: {
    title: 'Vysvetlenie od AI',
    explain: 'Vysvetliť pomocou AI',
    again: 'Vysvetliť znova',
    loading: 'Pripravujem vysvetlenie…',
  },
  draft: {
    title: 'Návrh textu tiketu (AI)',
    generate: 'Navrhnúť text tiketu (AI)',
    again: 'Navrhnúť znova',
    loading: 'Pripravujem návrh…',
    ticketTitle: 'Názov tiketu',
    ticketDescription: 'Popis',
    copy: 'Kopírovať',
    copied: 'Text tiketu bol skopírovaný do schránky.',
    copyFailed: 'Text sa nepodarilo skopírovať. Označte ho a skopírujte ručne.',
    create: 'Vytvoriť tiket z návrhu',
    close: 'Zavrieť návrh',
    notSaved:
      'Návrh sa nikam neuložil. Schválením odporúčania vznikne servisný tiket automaticky, vlastný tiket z návrhu vytvorte len ak ho naozaj potrebujete.',
  },
  errors: {
    tooManyRequests: 'Príliš veľa požiadaviek na asistenta, skúste to o chvíľu.',
    notConfigured: 'AI asistent nie je nakonfigurovaný.',
    unavailable: 'AI asistent je momentálne nedostupný, skúste to neskôr.',
    expired: 'Konverzácia vypršala alebo bola zmenená. Začnite novú konverzáciu.',
    invalid: 'Požiadavka pre asistenta nie je platná. Skráťte správu alebo začnite novú konverzáciu.',
  },
} as const
