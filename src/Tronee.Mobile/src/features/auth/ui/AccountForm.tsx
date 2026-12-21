import { useEffect, useRef, useState } from "react";
import {
  AccessibilityInfo,
  BackHandler,
  Platform,
  Text,
  TextInput,
  View,
  type TextInputProps,
} from "react-native";
import { useTroneeTheme } from "../../../theme";
import { IdentityError, type IdentityApi } from "../api/identityApi";
import type { AccountSession } from "../session/accountSession";
import { AccountAction, AccountPage, AccountText } from "./AccountPage";

const titles = {
  login: "Đăng nhập",
  register: "Đăng ký tài khoản",
  verify: "Xác minh email",
} as const;

type Mode = keyof typeof titles;

function message(error: unknown) {
  if (!(error instanceof IdentityError))
    return "Chưa thể kết nối. Vui lòng thử lại.";
  if (error.status === 429)
    return "Bạn đã gửi nhiều yêu cầu. Vui lòng thử lại sau.";
  switch (error.code) {
    case "credentials_invalid":
      return "Email hoặc mật khẩu chưa đúng.";
    case "email_verification_required":
      return "Vui lòng xác minh email để đăng nhập.";
    case "verification_link_invalid":
      return "Mã xác minh đã hết hiệu lực. Hãy yêu cầu gửi lại email.";
    case "registration_invalid":
      return "Hãy kiểm tra email, tên hiển thị và mật khẩu.";
    case "email_invalid":
      return "Địa chỉ email chưa hợp lệ.";
    default:
      return "Chưa thể hoàn tất yêu cầu. Hãy kiểm tra kết nối rồi thử lại.";
  }
}

function Field({ label, ...props }: TextInputProps & { label: string }) {
  const { colors, font, radius, typography, space, touchTarget } =
    useTroneeTheme();
  const [focused, setFocused] = useState(false);
  return (
    <View style={{ gap: space[1] }}>
      <Text
        style={{
          color: colors.text,
          fontFamily: font.family,
          fontSize: typography.body.size,
        }}
      >
        {label}
      </Text>
      <TextInput
        {...props}
        accessibilityLabel={label}
        onFocus={() => setFocused(true)}
        onBlur={() => setFocused(false)}
        selectionColor={colors.link}
        style={{
          borderWidth: 2,
          borderColor: focused ? colors.focus : colors.secondaryBorder,
          borderRadius: radius.md,
          backgroundColor: colors.card,
          color: colors.text,
          paddingHorizontal: space[2],
          paddingVertical: space[2],
          fontFamily: font.family,
          fontSize: typography.body.size,
          minHeight:
            Platform.OS === "android"
              ? touchTarget.androidMinHeight
              : touchTarget.minHeight,
        }}
      />
    </View>
  );
}

export function AccountForm({
  api,
  session,
  hint,
}: {
  api: IdentityApi;
  session: AccountSession;
  hint: string | null;
}) {
  const [mode, setMode] = useState<Mode>("login");
  const [email, setEmail] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [password, setPassword] = useState("");
  const [feedback, setFeedback] = useState("");
  const [busy, setBusy] = useState(false);
  const submitted = useRef(false);

  useEffect(() => {
    if (mode === "login") return;
    const handler = BackHandler.addEventListener("hardwareBackPress", () => {
      if (!submitted.current) navigate("login");
      return true;
    });
    return () => handler.remove();
  }, [mode]);

  useEffect(() => {
    if (feedback && Platform.OS === "ios") {
      AccessibilityInfo.announceForAccessibility(feedback);
    }
  }, [feedback]);

  function navigate(next: Mode) {
    setMode(next);
    setPassword("");
    setFeedback("");
  }

  async function run(operation: () => Promise<void>) {
    if (submitted.current) return;
    submitted.current = true;
    setBusy(true);
    setFeedback("");
    try {
      await operation();
    } catch (error) {
      if (
        error instanceof IdentityError &&
        error.code === "email_verification_required"
      ) {
        navigate("verify");
      }
      setFeedback(message(error));
    } finally {
      submitted.current = false;
      setBusy(false);
    }
  }

  async function submit() {
    const address = email.trim();
    if (!address.includes("@")) {
      setFeedback("Hãy nhập địa chỉ email của bạn.");
      return;
    }
    if (mode === "register") {
      const name = displayName.trim();
      if (!name || password.length < 15) {
        setFeedback("Hãy nhập tên hiển thị và mật khẩu ít nhất 15 ký tự.");
        return;
      }
      await api.register(name, address, password);
      navigate("verify");
      setFeedback(
        "Nếu có thể xác minh địa chỉ này, Tronee sẽ gửi email hướng dẫn.",
      );
      return;
    }
    if (!password) {
      setFeedback("Hãy nhập mật khẩu.");
      return;
    }
    await session.login(address, password);
  }

  async function resend() {
    if (!email.trim().includes("@")) {
      setFeedback("Hãy nhập địa chỉ email cần xác minh.");
      return;
    }
    await api.resendVerification(email.trim());
    setFeedback("Nếu địa chỉ này cần xác minh, Tronee sẽ gửi email hướng dẫn.");
  }

  return (
    <AccountPage title={titles[mode]}>
      {hint && <AccountText status>{hint}</AccountText>}
      {mode === "register" && (
        <Field
          label="Tên hiển thị"
          autoComplete="name"
          value={displayName}
          onChangeText={setDisplayName}
          maxLength={100}
          editable={!busy}
        />
      )}
      <Field
        label="Email"
        keyboardType="email-address"
        autoComplete="email"
        autoCapitalize="none"
        autoCorrect={false}
        value={email}
        onChangeText={setEmail}
        maxLength={254}
        editable={!busy}
      />
      {mode === "verify" ? (
        <AccountText>
          Mở liên kết xác minh trong email bằng trình duyệt, sau đó quay lại
          đăng nhập.
        </AccountText>
      ) : (
        <Field
          label="Mật khẩu"
          autoComplete={
            mode === "register" ? "new-password" : "current-password"
          }
          autoCapitalize="none"
          autoCorrect={false}
          secureTextEntry
          maxLength={128}
          value={password}
          onChangeText={setPassword}
          onSubmitEditing={() => void run(submit)}
          editable={!busy}
        />
      )}
      {mode === "register" && (
        <AccountText>Mật khẩu có ít nhất 15 ký tự.</AccountText>
      )}
      {feedback.length > 0 && <AccountText status>{feedback}</AccountText>}
      <AccountAction
        primary
        label={
          busy
            ? "Đang gửi yêu cầu"
            : mode === "verify"
              ? "Gửi lại email"
              : titles[mode]
        }
        busy={busy}
        disabled={busy}
        onPress={() => void run(mode === "verify" ? resend : submit)}
      />
      {mode === "login" ? (
        <>
          <AccountAction
            label={titles.register}
            disabled={busy}
            onPress={() => navigate("register")}
          />
          <AccountAction
            label={titles.verify}
            disabled={busy}
            onPress={() => navigate("verify")}
          />
        </>
      ) : (
        <AccountAction
          label="Về đăng nhập"
          disabled={busy}
          onPress={() => navigate("login")}
        />
      )}
    </AccountPage>
  );
}
