export const BRAND_COLORS = {
  gold: '#D9B46A',
  goldDark: '#9C7A3C',
  goldText: '#7D5F26',
  goldHover: '#CFA65A',
  ink: '#2B2416',
  cream: '#FAF6EC',
  surface: '#F1EEE6',
  border: '#E8E1D2',
  muted: '#5C5040',
  white: '#FFFFFF',
  darkCard: '#3A3120',
  darkMuted: '#CFC4AE',
  darkBorder: '#4A3F2B',
} as const;

export const BRAND_THEME_COLOR = {
  light: BRAND_COLORS.cream,
  dark: BRAND_COLORS.ink,
  manifest: BRAND_COLORS.ink,
} as const;

export const BRAND_ASSETS = {
  faviconIco: '/favicon.ico',
  faviconSvg: '/brand/Tronee-favicon.svg',
  symbolSvg: '/brand/Tronee-bieu-tuong.svg',
  logoHorizontalLight: '/brand/Tronee-logo-ngang.svg',
  logoHorizontalDark: '/brand/Tronee-logo-ngang-nen-toi.svg',
  manifest: '/site.webmanifest',
} as const;
