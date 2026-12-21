import { useColorScheme } from "react-native";

import { resolveTroneeTheme, type TroneeTheme } from "./theme";

export function useTroneeTheme(): TroneeTheme {
  const colorScheme = useColorScheme();
  return resolveTroneeTheme(colorScheme);
}
