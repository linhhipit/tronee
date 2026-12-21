import { fetch } from "expo/fetch";
import { useEffect, useMemo, useRef, useState } from "react";
import {
  AccessibilityInfo,
  Platform,
  Pressable,
  ScrollView,
  StatusBar,
  StyleSheet,
  Text,
  View,
} from "react-native";
import { SafeAreaView } from "react-native-safe-area-context";

import { readApiConfiguration } from "./config";
import { checkHealth, type HealthResults, type HealthStatus } from "./health";
import { useTroneeTheme, type TroneeTheme } from "./theme";

const api = readApiConfiguration(process.env.EXPO_PUBLIC_API_ORIGIN);

const statusText: Record<HealthStatus, string> = {
  healthy: "Healthy",
  unavailable: "Unavailable",
  unexpected: "Unexpected response",
  offline: "Could not reach the API",
  timeout: "Request timed out",
  cancelled: "Check cancelled",
};

function describeResults(results: HealthResults): string {
  return `Liveness: ${statusText[results.live]}\nReadiness: ${statusText[results.ready]}`;
}

export function FoundationScreen() {
  const theme = useTroneeTheme();
  const styles = useMemo(() => createStyles(theme), [theme]);
  const [results, setResults] = useState<HealthResults>();
  const [checking, setChecking] = useState(false);
  const [buttonFocused, setButtonFocused] = useState(false);
  const activeCheck = useRef<AbortController | null>(null);

  useEffect(() => () => activeCheck.current?.abort(), []);

  async function refreshHealth() {
    if (api.status !== "configured" || activeCheck.current) {
      return;
    }

    const request = new AbortController();
    activeCheck.current = request;
    setChecking(true);

    const nextResults = await checkHealth(api.origin, fetch, request.signal);
    activeCheck.current = null;
    if (!request.signal.aborted) {
      setResults(nextResults);
      setChecking(false);
      if (Platform.OS === "ios") {
        AccessibilityInfo.announceForAccessibility(
          describeResults(nextResults),
        );
      }
    }
  }

  const status = checking
    ? "Checking liveness and readiness…"
    : results
      ? describeResults(results)
      : "Run a check to see liveness and readiness.";

  return (
    <SafeAreaView style={styles.safeArea}>
      <StatusBar barStyle={theme.statusBarStyle} />
      <ScrollView contentContainerStyle={styles.content}>
        <View style={styles.panel}>
          <Text accessibilityRole="header" style={styles.title}>
            Tronee Development
          </Text>
          <View style={styles.health}>
            <Text accessibilityRole="header" style={styles.subtitle}>
              API health
            </Text>
            {api.status === "configured" ? (
              <>
                <Text accessibilityLiveRegion="polite" style={styles.text}>
                  {status}
                </Text>
                <Pressable
                  accessibilityRole="button"
                  accessibilityState={{ disabled: checking, busy: checking }}
                  disabled={checking}
                  hitSlop={2}
                  onBlur={() => setButtonFocused(false)}
                  onFocus={() => setButtonFocused(true)}
                  onPress={refreshHealth}
                  style={({ pressed }) => [
                    styles.button,
                    (pressed || checking) && styles.buttonPressed,
                    buttonFocused && styles.buttonFocused,
                  ]}
                >
                  <Text style={styles.buttonText}>Check API health</Text>
                </Pressable>
              </>
            ) : (
              <Text style={styles.text}>
                {api.status === "invalid"
                  ? "Set EXPO_PUBLIC_API_ORIGIN to an HTTPS origin."
                  : "Set EXPO_PUBLIC_API_ORIGIN to enable checks."}
              </Text>
            )}
          </View>
        </View>
      </ScrollView>
    </SafeAreaView>
  );
}

function createStyles(theme: TroneeTheme) {
  const fontFamily = Platform.select({
    web: theme.font.stack,
    default: theme.font.family,
  });

  return StyleSheet.create({
    safeArea: {
      flex: 1,
      backgroundColor: theme.colors.background,
    },
    content: {
      flexGrow: 1,
      alignItems: "center",
      justifyContent: "center",
      padding: theme.space[4],
    },
    panel: {
      width: "100%",
      maxWidth: 480,
      gap: theme.space[4],
    },
    title: {
      color: theme.colors.text,
      fontFamily,
      fontSize: theme.typography.h1.size,
      lineHeight: theme.typography.h1.lineHeight,
      fontWeight: theme.typography.h1.weight,
    },
    health: {
      backgroundColor: theme.colors.card,
      borderColor: theme.colors.border,
      borderWidth: 1,
      borderRadius: theme.radius.lg,
      padding: theme.space[4],
      gap: theme.space[2],
    },
    subtitle: {
      color: theme.colors.text,
      fontFamily,
      fontSize: theme.typography.h3.size,
      lineHeight: theme.typography.h3.lineHeight,
      fontWeight: theme.typography.h3.weight,
    },
    text: {
      color: theme.colors.textMuted,
      fontFamily,
      fontSize: theme.typography.body.size,
      lineHeight: theme.typography.body.lineHeight,
      fontWeight: theme.typography.body.weight,
    },
    button: {
      minHeight: Platform.select({
        android: theme.touchTarget.androidMinHeight,
        default: theme.touchTarget.minHeight,
      }),
      minWidth: Platform.select({
        android: theme.touchTarget.androidMinWidth,
        default: theme.touchTarget.minWidth,
      }),
      justifyContent: "center",
      alignItems: "center",
      borderRadius: theme.radius.pill,
      borderWidth: 2,
      borderColor: "transparent",
      backgroundColor: theme.colors.primary,
      paddingHorizontal: theme.space[4],
      paddingVertical: theme.space[1],
    },
    buttonPressed: {
      backgroundColor: theme.colors.primaryPressed,
      borderColor: theme.colors.focus,
    },
    buttonFocused: {
      outlineWidth: theme.touchTarget.focusRingWidth,
      outlineColor: theme.colors.focus,
      outlineOffset: theme.touchTarget.focusRingOffset,
      outlineStyle: "solid",
    },
    buttonText: {
      color: theme.colors.onPrimary,
      fontFamily,
      fontSize: theme.typography.body.size,
      lineHeight: theme.typography.body.lineHeight,
      fontWeight: theme.font.weights.semibold,
      textAlign: "center",
    },
  });
}
