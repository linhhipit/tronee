import { fetch } from "expo/fetch";
import { useEffect, useRef, useState } from "react";
import {
  AccessibilityInfo,
  Platform,
  Pressable,
  ScrollView,
  StyleSheet,
  Text,
  View,
} from "react-native";
import { SafeAreaView } from "react-native-safe-area-context";

import { readApiConfiguration } from "./config";
import { checkHealth, type HealthResults, type HealthStatus } from "./health";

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
  const [results, setResults] = useState<HealthResults>();
  const [checking, setChecking] = useState(false);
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
                  onPress={refreshHealth}
                  style={({ pressed }) => [
                    styles.button,
                    (pressed || checking) && styles.buttonInactive,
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

const styles = StyleSheet.create({
  safeArea: { flex: 1, backgroundColor: "#F4F6F8" },
  content: {
    flexGrow: 1,
    alignItems: "center",
    justifyContent: "center",
    padding: 24,
  },
  panel: { width: "100%", maxWidth: 480, gap: 24 },
  title: { color: "#17202B", fontSize: 32, fontWeight: "700" },
  health: {
    backgroundColor: "#FFFFFF",
    borderRadius: 16,
    padding: 20,
    gap: 12,
  },
  subtitle: { color: "#17202B", fontSize: 20, fontWeight: "700" },
  text: { color: "#344252", fontSize: 16, lineHeight: 24 },
  button: {
    minHeight: 48,
    justifyContent: "center",
    borderRadius: 10,
    backgroundColor: "#243A51",
    paddingHorizontal: 16,
    paddingVertical: 12,
  },
  buttonInactive: { backgroundColor: "#415B73" },
  buttonText: {
    color: "#FFFFFF",
    fontSize: 16,
    fontWeight: "600",
    textAlign: "center",
  },
});
