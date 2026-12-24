using Xunit;

namespace Smoke.Platform.Tests;

public sealed class PlatformTests
{
    [Fact]
    public void GamepadRadialDeadzoneAndSaturationFollowUnitCircle() =>
        PlatformCases.ValidateGamepadRadialDeadzoneAndSaturation();

    [Fact]
    public void GamepadButtonsConnectionEdgesAndFocusLossAreConsistent() =>
        PlatformCases.ValidateGamepadButtonsConnectionEdgesAndFocusReset();

    [Fact]
    public void KeyboardIgnoresStrayRepeatsAndClearsOnFocusLoss() =>
        PlatformCases.ValidateKeyboardStrayRepeatAndFocusReset();

    [Fact]
    public void InputActionMapCombinesMultiBindingsAndClampsUnitDisk() =>
        PlatformCases.ValidateInputActionMapMultiBindingAxesAndUnitDisk();

    [Fact]
    public void InputActionMapSupportsRemappingFocusClearAndAotTokens() =>
        PlatformCases.ValidateInputActionMapRemappingFocusLossAndTokens();

    [Fact]
    public void InputActionMapHotPathAllocatesZeroBytes() =>
        PlatformCases.ValidateZeroAllocationHotPath();

    [Fact]
    public void ScriptedInputParsesAndValidatesGamepadCommands() =>
        PlatformCases.ValidateScriptedInputGamepadParsing();

    [Fact]
    public void ControlPreferencesStoreRoundTripsAndRecoversFromInvalidFiles() =>
        PlatformCases.ValidateControlPreferencesStoreRoundTripAndRecovery();

    [Fact]
    public void NativeBackendsNormalizeInputsAndLifecycleCleanly() =>
        PlatformCases.ValidateNativeBackendNormalizationAndLifecycle();

    [Fact]
    public void InputActionMapTracksActiveDeviceDisplayLabelsAndCapture() =>
        PlatformCases.ValidateActiveDeviceDetectionDisplayLabelsAndCapture();

    [Fact]
    public void RuntimeOverlayCanvasBuildsHudPrimitivesWithZeroAllocations() =>
        PlatformCases.ValidateRuntimeOverlayCanvasAndZeroAllocationHudRebuild();
}
