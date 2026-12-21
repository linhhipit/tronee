export const brandColors = {
  gold: "#D9B46A",
  goldDark: "#9C7A3C",
  goldText: "#7D5F26",
  goldPressed: "#CFA65A",
  ink: "#2B2416",
  cream: "#FAF6EC",
  surface: "#F1EEE6",
  border: "#E8E1D2",
  muted: "#5C5040",
  white: "#FFFFFF",
  darkCard: "#3A3120",
  darkMuted: "#CFC4AE",
  darkBorder: "#4A3F2B",
} as const;

export type BrandColorName = keyof typeof brandColors;
export type BrandHexColor = (typeof brandColors)[BrandColorName];

export type FontWeight = "400" | "500" | "600" | "700";

export type TypeStyleToken = Readonly<{
  size: number;
  lineHeight: number;
  weight: FontWeight;
}>;

export const fontTokens = {
  family: "Be Vietnam Pro",
  fallback: "system-ui, -apple-system, Segoe UI, Roboto, Arial, sans-serif",
  stack:
    "Be Vietnam Pro, system-ui, -apple-system, Segoe UI, Roboto, Arial, sans-serif",
  weights: {
    regular: "400",
    medium: "500",
    semibold: "600",
    bold: "700",
  },
} as const satisfies Readonly<{
  family: string;
  fallback: string;
  stack: string;
  weights: Readonly<
    Record<"regular" | "medium" | "semibold" | "bold", FontWeight>
  >;
}>;

export type TypeScaleLevel =
  "display" | "h1" | "h2" | "h3" | "body" | "small" | "caption";

export type TypeScale = Readonly<Record<TypeScaleLevel, TypeStyleToken>>;

export const typeScale: TypeScale = {
  display: { size: 48, lineHeight: 56, weight: "700" },
  h1: { size: 36, lineHeight: 44, weight: "700" },
  h2: { size: 28, lineHeight: 36, weight: "700" },
  h3: { size: 20, lineHeight: 28, weight: "600" },
  body: { size: 16, lineHeight: 24, weight: "400" },
  small: { size: 14, lineHeight: 20, weight: "500" },
  caption: { size: 13, lineHeight: 18, weight: "500" },
} as const;

export const mobileTypeScale: TypeScale = {
  display: { size: 36, lineHeight: 44, weight: "700" },
  h1: { size: 28, lineHeight: 36, weight: "700" },
  h2: { size: 28, lineHeight: 36, weight: "700" },
  h3: { size: 20, lineHeight: 28, weight: "600" },
  body: { size: 16, lineHeight: 24, weight: "400" },
  small: { size: 14, lineHeight: 20, weight: "500" },
  caption: { size: 13, lineHeight: 18, weight: "500" },
} as const;

export const radiusTokens = {
  sm: 8,
  md: 12,
  lg: 20,
  pill: 999,
} as const;

export type RadiusTokens = typeof radiusTokens;

export const spaceTokens = [4, 8, 12, 16, 24, 32, 48, 64] as const;

export type SpaceTokens = typeof spaceTokens;

export const touchTargetTokens = {
  minHeight: 44,
  minWidth: 44,
  androidMinHeight: 48,
  androidMinWidth: 48,
  focusRingWidth: 3,
  focusRingOffset: 2,
} as const;

export type TouchTargetTokens = typeof touchTargetTokens;
