[Windows Store](https://apps.microsoft.com/detail/9ppsvwj4z4qz) | [Download Portable](https://github.com/poulicek/BrightnessControl/releases)

# BrightnessControl

Tiny tray icon app enabling you to control brightness of your screen. Ideal for desktops while working at night when the only option to control the brightness is to use the buttons on the monitor. The monitor must have DDC protocol enabled (most modern monitors have).

With the latest version you can adjust the brightness just by scrolling with your mouse hovered over the icon, just like adjusting audio volume in Win 11.

![Brightness Control](https://raw.githubusercontent.com/poulicek/BrightnessControl/master/Resources/menu2.png)

## Updates

The portable version checks the latest GitHub release a minute after start and every 12 hours. When a newer version is out, it downloads it, verifies its SHA-256 checksum, replaces itself and restarts. Pre-releases are never installed. Turn it off with *Install updates automatically* in the menu, or check right away with *Check for updates*. The version from Windows Store is updated by the Store.

Maintainers: set the version in `Source/Properties/AssemblyInfo.cs` and push the matching tag (`git tag v1.4`, `git push origin v1.4`). The workflow publishes a pre-release. Once tested, promote it on GitHub with *Set as the latest release*, which ships it to the users.

### Microsoft Store

The *Store* workflow packs the files of a GitHub release and submits them to the Store. Run it by hand from the *Actions* tab (it creates a draft in Partner Center unless told otherwise), or set the repository variable `STORE_PUBLISH` to `true` and every release promoted to the latest one is submitted automatically. Microsoft still certifies each submission. The texts of the Store page, including *What's new*, stay as they are in Partner Center.

One-time setup:

1. In Partner Center, *Account settings* > *Tenants*: associate a Microsoft Entra tenant.
2. In *User management* > *Microsoft Entra applications*: add an application, give it the *Manager* role and create a key.
3. In the GitHub repository, *Settings* > *Secrets and variables* > *Actions*: add the secrets `STORE_TENANT_ID`, `STORE_CLIENT_ID`, `STORE_CLIENT_SECRET` (the key) and `STORE_SELLER_ID` (*Account settings* > *Identifiers*). The key expires, so it has to be renewed from time to time.
