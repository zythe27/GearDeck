# Axiontune

Change and save your mouse, keyboard and controller settings on Windows, with one app that adapts to what you plug in.

## Download

**[Download Axiontune.zip](https://github.com/zythe27/GearDeck/releases/latest/download/Axiontune.zip)**

1. Right-click **Axiontune.zip**, choose **Properties**, tick **Unblock** at the bottom, and click **OK**.
2. Right-click the zip again and choose **Extract All**.
3. Open the folder and double-click **Start Axiontune.cmd**. Axiontune asks if you want to install it: click **Yes**. It then opens from your Start menu and desktop, and you can delete the downloaded files.

**Why step 1?** Windows marks downloaded files, and Smart App Control blocks downloaded files that aren't signed, like **Start Axiontune.cmd**. Axiontune is free and isn't signed. Unblocking the zip tells Windows you trust this download. If you skipped it, delete the extracted folder and start again from step 1.

Axiontune updates itself: it checks for a new version when it starts and every few hours, and shows a bar with a **Restart to update** button when one is ready.

## What it does

- **Mouse:** pointer speed, clicking, scrolling; DPI and polling rate on Logitech, Razer, SteelSeries and Corsair mice; **Find the best settings** for any mouse.
- **Keyboard:** repeat speed; polling rate on Logitech, Razer, Corsair and GravaStar keyboards; key response, travel test and lights on GravaStar keyboards.
- **Controllers:** live test, polling test and vibration for any controller.
  - GameSir (Tarantula CE, G7 Pro 8K, K2 8K): polling rate up to 8K, vibration strength, stick and trigger calibration.
  - PlayStation (DualSense, DualSense Edge, DualShock 4, Battle Beaver versions): light bar, player and mic lights, trigger resistance, stick calibration, and 1K to 8K polling with the hidusbf driver.
- Profiles, auto switch by app, light and dark mode, any app color.

## Faster PlayStation polling (optional)

2K to 8K on a DualSense needs the hidusbf driver by SweetLow (signed by Battle Beaver Customs).
Axiontune doesn't install it: follow Battle Beaver's guide at https://battlebeavercustoms.com/pages/overclocking,
then pick the rate on Axiontune's **Controller > Polling test** tab.

## Credits

- PlayStation calibration commands follow the open-source dualshock-tools project (MIT licence).
- hidusbf by SweetLow (public domain), signed by Battle Beaver Customs.