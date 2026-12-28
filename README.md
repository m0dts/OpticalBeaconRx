# OpticalBeaconRx

A Windows receiver for GPS-locked optical beacons. It uses a USB soundcard plus a GPS module's 1 PPS pulse to time the received audio against UTC, then:

- shows a spectrum and waterfall, with selectable decimation and ± zoom around the carrier
- measures the carrier frequency (to fractions of a millihertz) and its S/N in 1 Hz
- shows the carrier's S/N beside its peak on the zoomed spectrum, ignoring nearby spurious carriers (this figure is per FFT bin, so it changes with the FFT size and decimation)
- plays the received audio on the Windows default output (speaker button, with a Listen level slider)
- decodes EbNaut messages (built-in decoder, same format as Paul Nicholson's ebnaut)
- decodes Q65 automatically using WSJT-X's jt9 decoder (if WSJT-X is installed)
- records GPS-timed baseband in 15-minute files so messages can be decoded again later
- makes long-period FFTs of the recordings (hours to days, coherent or averaged, down to µHz bins)

![OpticalBeaconRx main window](docs/screenshot.png)

**Download:** [Releases](https://github.com/m0dts/OpticalBeaconRx/releases): one self-contained `OpticalBeaconRx.exe`, nothing to install.

The matching transmitter is [EbNaut-Tx](https://github.com/m0dts/EbNaut-Tx).

## Requirements

- Windows 10 or 11, 64-bit. Nothing else to install: the .NET runtime is built in.
- A stereo USB soundcard with line input (e.g. Behringer UCA222), 48 kHz.
- A GPS module with a 1 PPS output and NMEA serial output (e.g. u-blox NEO-6M), plus a USB-serial adapter (3.3 V logic). Optional: see [Running without GPS](#running-without-gps).
- Optional, for Q65: [WSJT-X](https://wsjt.sourceforge.io/wsjtx.html). OpticalBeaconRx looks for `jt9.exe` at `C:\WSJT\wsjtx\bin\jt9.exe`; change the path in the Q65 decoder settings if WSJT-X is installed elsewhere.

## Wiring

```
Optical receiver audio  ->  soundcard LEFT input
GPS PPS                 ->  10 kOhm  ->  soundcard RIGHT input
                                     |
                                   1 kOhm   (optional: 470 nF across it, see below)
                                     |
                                    GND
GPS TX                  ->  USB-serial RX     (NMEA time and fix)
GPS RX                  <-  USB-serial TX     (only needed for "Detect module" and u-blox setup)
GPS GND                 ->  USB-serial GND
```

The divider brings the 3.3 V PPS pulse down to a few hundred millivolts for the line input. If your PPS is on the left channel instead, tick "Swap L/R" on the PPS scope tab.

Windows audio effects ("audio enhancements") are bypassed automatically: the soundcard is opened as a raw stream. The Debug tab says so at Start, or warns if the driver doesn't allow it (then turn enhancements off in Windows Sound settings). The soundcard's Windows default format must be the same sample rate you choose (usually 48000 Hz).

## PPS timing modes (PPS scope tab, "Timing")

- **Edge** (default): times the raw PPS pulse by its leading edge.
- **Centroid**: times the centre of a smoothed pulse, as vlfrx-tools does. More precise (sub-microsecond) but needs the pulse shaped into a smooth hump:
  1. GPS module tab: Detect module, set "u-blox PPS width" to 2 ms, "Write u-blox PPS", then "Save to GPS" (u-blox 6 to M8 and M10; the usual default is 100 ms).
  2. Fit a 470 nF film or C0G capacitor across the 1 kOhm resistor of the divider (time constant about 0.43 ms).
  3. Check the PPS scope shows one smooth hump per second, then choose Centroid.

The PPS scope triggers on each pulse and shows the last 8 pulses overlaid on the right, so the pulse shape and its timing jitter are easy to see.

## Getting started

1. Unzip anywhere and run `OpticalBeaconRx.exe`. (Windows may ask to confirm the first time, because the program is not code-signed.)
2. Choose the soundcard (the sample rate follows its Windows setting), the GPS COM port and baud rate (usually 9600; u-blox M10 modules such as the G10A-F30 use 38400).
3. Press Start. Within about 20 seconds the status bar should show "PPS LOCKED" and the UTC time. The GPS needs a fix first; the GPS module tab shows its status.
4. Decoder area (left panel): tick EbNaut or Q65 (one at a time).
   - **EbNaut:** set carrier frequency, symbol period, number of characters, code (e.g. 8K19A), CRC bits and the message start time (UTC). Press Decode once the message has ended (or earlier: the rest is padded), or tick "Auto decode at message end". "Advanced" opens the frequency/time search and known-message options.
   - **Q65:** set the period, submode and frequency. Each period is decoded automatically about half a minute after it ends.

Decodes appear on the Decodes tab. Double-click an EbNaut row to see that message's level, phase and S/N over time on the Decode quality tab.

Q65 S/N is reported on the WSJT-X scale (noise in 2500 Hz), so a very strong optical signal reads only 10-20 dB there; that is normal.

## Listening to the input

The speaker button beside Refresh plays the signal channel on the Windows default output device, about a quarter of a second behind the input (about a second with a TCP stream). It is off each time the program starts. **Listen level** (-20 to +60 dB) only affects what you hear, not reception or recordings. Raise it gradually: a sudden strong signal can be very loud.

## FFT from Recording

"FFT from Recording..." (Spectrum / waterfall panel) makes one long spectrum from the recorded baseband (`.ebb` files, ±50 Hz around the LO they were recorded at).

![FFT from Recording](docs/fft-from-recording.png)

- **Timeline:** green = recorded. Wheel zooms (weeks, days, hours, minutes), right-drag pans, left-drag selects a period, double-click a green block selects it.
- **Recording LO:** every LO found in the folder; a red warning shows if the receiver's LO or the Centre is outside the recorded band.
- **Span:** ±50 Hz, or mixed to a Centre and decimated to ±4 Hz, ±0.4 Hz or ±40 mHz for much longer periods (filtered, so strong lines elsewhere don't alias in).
- **Mode:** Coherent (one FFT over the whole period: bins of 1/T) or Averaged (Hann, 50% overlap, at the resolution you set).
- The plot zooms with the wheel; right-click zooms on the strongest peak and sets it as the Centre. The readout gives the peak frequency, its offset from the LO and its S/N in the bin and in 1 Hz. Save CSV / PNG export the zoomed view.

## Using an EbNaut-Tx box as the GPS

An [EbNaut-Tx](https://github.com/m0dts/EbNaut-Tx) transmitter in "GPS passthrough" mode looks exactly like a plain GPS on its COM port, with 1 PPS on TIMEPULSE.

## Running without GPS

Choose "(none)" as the NMEA port. Time then comes from the PC clock and the soundcard is assumed to run at exactly its nominal rate. Good for monitoring, Q65 and short tests, but frequency accuracy depends on the soundcard crystal and long EbNaut messages may fail. Keep the PC clock synced (Windows time / NTP).

## vlfrx-tools TCP stream input

Set Source to "vlfrx-tools TCP stream" and enter the server as host:port (e.g. `192.168.1.85:42001`). Both the vtvorbis (Ogg) stream and the raw vtcat format are detected automatically. The stream is already GPS-timestamped by the server, so the NMEA port, PPS and sample-rate settings are disabled. The status line shows how far behind real time the stream is; it reconnects by itself if the server drops.

## If something doesn't work

- **No "PPS LOCKED":** open the PPS scope tab. It needs a clear pulse once per second, well above the dashed threshold line. Check the divider, the input level in Windows sound settings, and that the input is stereo (the status bar warns about MONO INPUT).
- **Soundcard:** the Sample rate list shows the rate the card runs at in Windows (the only one that works without resampling); the note under it lists the other rates it supports. To change it, click **Sound settings...** > the card > Properties > Advanced. A red note means the card is mono or missing. On Start, a mono card is switched to 2 channel, 16 bit automatically (this changes the Windows setting for every program; the Debug tab says so). If Windows won't change it, the card is opened in exclusive mode instead, and no other program can use that input meanwhile.
- **No time:** check the COM port and baud rate. The GPS module tab shows whether NMEA is arriving, whether the GPS has a fix, and the satellites used, received and visible with their signal strength.
- **No EbNaut decode:** check the start time and settings match the transmitter. EbNaut "Advanced" can widen the frequency and time search, and "Known message" shows whether the expected signal is present.
- **Files:** recordings, decodes (`ebnaut_decodes.txt`) and the log (`opticalbeaconrx.log`) go to the recording folder, by default `Documents\OpticalBeaconRx`. Settings are kept in `%APPDATA%\OpticalBeaconRx\settings.json`.

## Building

.NET 8 SDK: `dotnet build -c Release`. Single-file release build:

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

## Credits

- EbNaut coding scheme and the original ebnaut.c decoder: Paul Nicholson. <https://www.i2phd.org/abelian/abelian.org/ebnaut/software_linux.html>. OpticalBeaconRx's EbNaut coding layer is a port of ebnaut.c v1.1.
- vlfrx-tools (PPS-timed soundcard recording, centroid PPS timing), Paul Nicholson: <https://www.i2phd.org/abelian/abelian.org/vlfrx-tools/>
- Q65 and the jt9 decoder: WSJT-X, Joe Taylor K1JT and the WSJT development group.
- Soundcard capture: NAudio by Mark Heath, <https://github.com/naudio/NAudio>
