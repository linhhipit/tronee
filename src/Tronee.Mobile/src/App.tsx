import { NavigationContainer } from "@react-navigation/native";
import { createNativeStackNavigator } from "@react-navigation/native-stack";
import { SafeAreaProvider } from "react-native-safe-area-context";

import { AccountRuntime } from "./shell/AccountRuntime";

type RootStackParams = {
  Account: undefined;
};

const Stack = createNativeStackNavigator<RootStackParams>();

export function App() {
  return (
    <SafeAreaProvider>
      <NavigationContainer>
        <Stack.Navigator screenOptions={{ headerShown: false }}>
          <Stack.Screen name="Account" component={AccountRuntime} />
        </Stack.Navigator>
      </NavigationContainer>
    </SafeAreaProvider>
  );
}
