using Smoke.Platform.Tests;

PlatformCases.ValidateGamepadRadialDeadzoneAndSaturation();
PlatformCases.ValidateGamepadButtonsConnectionEdgesAndFocusReset();
PlatformCases.ValidateKeyboardStrayRepeatAndFocusReset();
PlatformCases.ValidateInputActionMapMultiBindingAxesAndUnitDisk();
PlatformCases.ValidateInputActionMapRemappingFocusLossAndTokens();
PlatformCases.ValidateZeroAllocationHotPath();
PlatformCases.ValidateScriptedInputGamepadParsing();
PlatformCases.ValidateControlPreferencesStoreRoundTripAndRecovery();
PlatformCases.ValidateNativeBackendNormalizationAndLifecycle();
PlatformCases.ValidateActiveDeviceDetectionDisplayLabelsAndCapture();
PlatformCases.ValidateRuntimeOverlayCanvasAndZeroAllocationHudRebuild();

Console.WriteLine("Native AOT gamepad deadzones, input action mapping, active device, display labels, capture, overlay canvas, zero-alloc hot path, scripted parsing, control preferences, and backend normalization: PASS");
