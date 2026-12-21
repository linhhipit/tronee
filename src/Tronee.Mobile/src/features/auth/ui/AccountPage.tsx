import { useState, type ReactNode } from "react";
import {
  KeyboardAvoidingView,
  Platform,
  Pressable,
  ScrollView,
  StatusBar,
  Text,
  View,
} from "react-native";
import { SafeAreaView } from "react-native-safe-area-context";
import { useTroneeTheme } from "../../../theme";

export function AccountPage({
  title,
  children,
}: {
  title: string;
  children?: ReactNode;
}) {
  const { colors, font, typography, space, statusBarStyle } = useTroneeTheme();
  return (
    <SafeAreaView style={{ flex: 1, backgroundColor: colors.background }}>
      <StatusBar barStyle={statusBarStyle} />
      <KeyboardAvoidingView
        behavior={Platform.OS === "ios" ? "padding" : undefined}
        style={{ flex: 1 }}
      >
        <ScrollView
          keyboardShouldPersistTaps="handled"
          contentContainerStyle={{ padding: space[4], alignItems: "center" }}
        >
          <View style={{ width: "100%", maxWidth: 480, gap: space[3] }}>
            <Text
              accessibilityRole="header"
              style={{
                color: colors.text,
                fontFamily: font.family,
                fontSize: typography.h1.size,
                fontWeight: typography.h1.weight,
              }}
            >
              {title}
            </Text>
            {children}
          </View>
        </ScrollView>
      </KeyboardAvoidingView>
    </SafeAreaView>
  );
}

export function AccountText({
  children,
  status,
}: {
  children: ReactNode;
  status?: boolean;
}) {
  const { colors, font, typography } = useTroneeTheme();
  return (
    <Text
      accessibilityRole={status ? "alert" : undefined}
      accessibilityLiveRegion={status ? "polite" : undefined}
      style={{
        color: colors.text,
        fontFamily: font.family,
        fontSize: typography.body.size,
      }}
    >
      {children}
    </Text>
  );
}

export function AccountAction({
  label,
  onPress,
  primary,
  selected,
  disabled,
  busy,
}: {
  label: string;
  onPress: () => void;
  primary?: boolean;
  selected?: boolean;
  disabled?: boolean;
  busy?: boolean;
}) {
  const { colors, font, radius, typography, touchTarget, space } =
    useTroneeTheme();
  const [focused, setFocused] = useState(false);
  const minimum =
    Platform.OS === "android"
      ? touchTarget.androidMinHeight
      : touchTarget.minHeight;
  return (
    <Pressable
      accessibilityRole="button"
      accessibilityState={{ disabled, busy, selected }}
      disabled={disabled}
      onPress={onPress}
      onFocus={() => setFocused(true)}
      onBlur={() => setFocused(false)}
      style={({ pressed }) => ({
        minHeight: minimum,
        minWidth: minimum,
        justifyContent: "center",
        alignItems: "center",
        paddingHorizontal: space[3],
        paddingVertical: space[2],
        borderRadius: radius.pill,
        borderWidth: 2,
        borderColor: focused
          ? colors.focus
          : primary
            ? "transparent"
            : colors.secondaryBorder,
        backgroundColor: primary
          ? pressed
            ? colors.primaryPressed
            : colors.primary
          : selected || pressed
            ? colors.surface
            : "transparent",
        outlineColor: colors.focus,
        outlineWidth: focused ? touchTarget.focusRingWidth : 0,
        outlineOffset: touchTarget.focusRingOffset,
      })}
    >
      <Text
        style={{
          textAlign: "center",
          color: primary ? colors.onPrimary : colors.text,
          fontFamily: font.family,
          fontSize: typography.body.size,
          fontWeight: font.weights.semibold,
        }}
      >
        {label}
      </Text>
    </Pressable>
  );
}
