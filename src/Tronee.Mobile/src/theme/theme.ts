import {
  brandColors,
  fontTokens,
  mobileTypeScale,
  radiusTokens,
  spaceTokens,
  touchTargetTokens,
  type BrandHexColor,
  type RadiusTokens,
  type SpaceTokens,
  type TouchTargetTokens,
  type TypeScale,
} from "./tokens.ts";

export type TroneeColorScheme = "light" | "dark";
export type SystemColorSchemeInput =
  TroneeColorScheme | "unspecified" | null | undefined;
export type StatusBarContentStyle = "dark-content" | "light-content";

export type TroneeThemeColors = Readonly<{
  background: BrandHexColor;
  surface: BrandHexColor;
  card: BrandHexColor;
  text: BrandHexColor;
  textMuted: BrandHexColor;
  link: BrandHexColor;
  primary: BrandHexColor;
  primaryPressed: BrandHexColor;
  onPrimary: BrandHexColor;
  secondaryBorder: BrandHexColor;
  border: BrandHexColor;
  focus: BrandHexColor;
}>;

export type TroneeTheme = Readonly<{
  colorScheme: TroneeColorScheme;
  statusBarStyle: StatusBarContentStyle;
  colors: TroneeThemeColors;
  font: typeof fontTokens;
  typography: TypeScale;
  radius: RadiusTokens;
  space: SpaceTokens;
  touchTarget: TouchTargetTokens;
}>;

export const lightTheme: TroneeTheme = {
  colorScheme: "light",
  statusBarStyle: "dark-content",
  colors: {
    background: brandColors.cream,
    surface: brandColors.surface,
    card: brandColors.white,
    text: brandColors.ink,
    textMuted: brandColors.muted,
    link: brandColors.goldText,
    primary: brandColors.gold,
    primaryPressed: brandColors.goldPressed,
    onPrimary: brandColors.ink,
    secondaryBorder: brandColors.goldDark,
    border: brandColors.border,
    focus: brandColors.goldDark,
  },
  font: fontTokens,
  typography: mobileTypeScale,
  radius: radiusTokens,
  space: spaceTokens,
  touchTarget: touchTargetTokens,
};

export const darkTheme: TroneeTheme = {
  colorScheme: "dark",
  statusBarStyle: "light-content",
  colors: {
    background: brandColors.ink,
    surface: brandColors.darkCard,
    card: brandColors.darkCard,
    text: brandColors.cream,
    textMuted: brandColors.darkMuted,
    link: brandColors.gold,
    primary: brandColors.gold,
    primaryPressed: brandColors.goldPressed,
    onPrimary: brandColors.ink,
    secondaryBorder: brandColors.goldDark,
    border: brandColors.darkBorder,
    // PO web/tokens.css:56 sets --color-focus: var(--tronee-gold) in dark mode.
    focus: brandColors.gold,
  },
  font: fontTokens,
  typography: mobileTypeScale,
  radius: radiusTokens,
  space: spaceTokens,
  touchTarget: touchTargetTokens,
};

export function resolveTroneeTheme(
  colorScheme: SystemColorSchemeInput,
): TroneeTheme {
  return colorScheme === "dark" ? darkTheme : lightTheme;
}
