// Osprey Relay for M365. All shared behaviour lives in OspreyRelay.UI; this exe supplies the edition.
await OspreyRelay.UI.RelayAppHost.Run(new OspreyRelay.App.M365Edition(), args);
