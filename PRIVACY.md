# Mizar privacy policy

Last updated: 4 December 2026. Applies to Mizar for Windows and Mizar for Android.

Mizar is a personal web browser. It has no servers, no accounts of its own, no analytics,
no telemetry and no advertising. Nothing you do in Mizar is sent to the author.

## Google Drive (bookmark sync)

Sync is optional and off until you connect a Google account in Mizar's settings.

- **Access requested:** only the `drive.file` scope. Mizar can see and change only the files it
  created itself: one file, `mizar-bookmarks.json`, with your bookmarks. It cannot see any other
  file in your Drive.
- **Use of the data:** the file is downloaded and uploaded directly between your device and Google
  Drive, to keep your bookmarks the same on your devices. It is not sent anywhere else, not shared,
  not sold and not used for any other purpose.
- **Storage:** the sign-in tokens stay on your device, encrypted (Windows DPAPI on Windows, the
  Android Keystore on Android). Disconnecting in Mizar's settings deletes them. You can also revoke
  Mizar's access at any time at <https://myaccount.google.com/permissions>.

Mizar's use of information received from Google APIs adheres to the
[Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy),
including the Limited Use requirements.

## Other network requests made by Mizar itself

Besides the websites you open, Mizar only downloads public files, and sends no personal data with them:

- ad-blocking filter lists and uBlock Origin's code, from GitHub and uBlock Origin's mirrors;
- on Windows, update checks against this project's GitHub releases.

## Data on your device

History (Windows only; Mizar for Android keeps none), bookmarks, settings and website data such as
cookies are stored only on your device. You can delete them from Mizar's settings.

## Contact

Questions: open an issue at <https://github.com/cezarmaxim1/Mizar/issues>.
