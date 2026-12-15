import expo from "eslint-config-expo/flat.js";

export default [
  { ignores: [".expo/**", "android/**", "ios/**", "dist/**"] },
  ...expo,
];
