# Balancy Erolabs integration for Unity

Module provides method to work with Erolabs's purchases system, authorisation, etc.

## Installation

### Via OpenUPM

The recommended way to install through OpenUPM:

```bash
openupm add co.balancy.erolabs
```

### Via Git URL

You can also install this package through the Unity Package Manager using Git:

1. Open **Unity Package Manager**  
2. Click the **“+”** button  
3. Select **“Add package from git URL”**  
4. Enter:  
   ```
   https://github.com/balancy-liveops/plugin_cpp_unity_erolabs.git
   ```

## EROLABS SDK

The package requires EROLABS SDK **V2 (2.2.4 or newer)**. It is not published to a registry, so add it to the project yourself:

1. Copy the `com.erolabs.sdk` folder from the SDK archive to `Packages/com.erolabs.sdk`
2. Check that **Erolabs > Enable** is ticked in the Unity menu

## Usage

```csharp
using Balancy.Platforms.Erolabs;

var network = ErolabsNetwork.ErolabsInstance;
network.Initialize();                  // from Start, registers the payment system
network.Login("GAME_ID", response =>   // after Balancy is initialized with BalancyPlatform.Erolabs
{
    if (response.Success) Debug.Log($"{network.GetUserInfo()?.UserId}, guest: {network.IsGuest()}");
});
```

`Login` initializes the EROLABS SDK with the game ID only. To set the Hyena `AppKey`, language or floating button style, call `SdkManager.Instance.InitializeAsync` with your own `SdkOptions` before `Login`.

Players can also log out or bind a guest account in the page behind the SDK's floating button. Listen to `SdkManager.Instance.UserStateChanged` and call `Login` again on `Logout`, `SessionExpired`, and on `AccountBound` when it does not come from your own `Login` or `BindGuest` call.

## Upgrading from the V1 SDK (Coresdk)

- Remove `Assets/Coresdk`, including the `coresdk-release` reference in `mainTemplate.gradle`
- `GetUserInfo` and `ReloadProfile` return `SdkUserProfile?` instead of `ProfileResult.user_info`
- `OpenWebBinding` is removed, the SDK opens the binding page in WebGL too
- The game ID must be numeric
