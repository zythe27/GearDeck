# GearDeck

Change and save your mouse, keyboard and controller settings on Windows, with one app that adapts to what you plug in.

## Download

**[Download GearDeck.zip](https://github.com/zythe27/GearDeck/releases/latest/download/GearDeck.zip)**

1. Download the zip, right-click it, choose **Extract All**.
2. Open the folder and double-click **Start GearDeck.cmd**.
3. In GearDeck, open **App** and click **Install on this PC** to add it to your Start menu.

GearDeck updates itself: it checks for a new version when it starts and every few hours, and asks you to restart when one is ready.

## What it does

- **Mouse:** pointer speed, clicking, scrolling; DPI and polling rate on Logitech mice.
- **Keyboard:** repeat speed; key response, travel test and lights on GravaStar keyboards.
- **Controllers:** live test, polling test and vibration for any controller.
  - GameSir (Tarantula CE, G7 Pro 8K, K2 8K): polling rate up to 8K, vibration strength, stick and trigger calibration.
  - PlayStation (DualSense, DualSense Edge, DualShock 4, Battle Beaver versions): light bar, player and mic lights, trigger resistance, stick calibration, and 1K to 8K polling with the hidusbf driver.
- Profiles, auto switch by app, light and dark mode, any app color.

## Faster PlayStation polling (optional)

2K to 8K on a DualSense needs the hidusbf driver by SweetLow (signed by Battle Beaver Customs).
GearDeck doesn't install it: follow Battle Beaver's guide at https://battlebeavercustoms.com/pages/overclocking,
then pick the rate on GearDeck's **Controller > Polling test** tab.

## Credits

- PlayStation calibration commands follow the open-source dualshock-tools project (MIT licence).
- hidusbf by SweetLow (public domain), signed by Battle Beaver Customs.