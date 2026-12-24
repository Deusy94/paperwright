# Paperwright

A Windows and Linux app for signing PDFs with an image of your signature, writing on them, filling in their forms, commenting on them, arranging their pages and printing them.
Add your signature once and reuse it on any document. You can also seal a PDF with a certificate (a PAdES signature), so that later changes are noticed.

[![Tests](https://github.com/Deusy94/paperwright/actions/workflows/tests.yml/badge.svg)](https://github.com/Deusy94/paperwright/actions/workflows/tests.yml)

## Install

Download the file for your system from the [Releases page](https://github.com/Deusy94/paperwright/releases). Paperwright is still a preview, so keep a copy of important PDFs.

- **Windows** 10 or 11: run `Paperwright-…-setup.exe`. It needs no administrator rights. The installer is not digitally signed, so Windows may warn you before it runs.
- **Debian 12, Ubuntu 22.04, Mint 21 or newer**, 64-bit Intel or AMD: `sudo apt install ./paperwright_…_amd64.deb`
- **Other Linux**, such as Fedora, openSUSE or Arch: unpack `paperwright-…-linux-x64.tar.gz` and run `sh install.sh` in it, which adds Paperwright to your applications menu. `sh install.sh remove` takes it away.

## Use

1. Open a PDF, or drop it on the window.
2. Choose **Add image** and pick a photo or scan of your signature. The paper background is removed for you.
3. Click the page where it should go. Drag it to move, drag a corner to resize, drag the round handle to turn (hold Shift for steps of 15°), press Delete to remove.
4. Save. The first save suggests a new `-signed.pdf` file next to the original.

With an image selected, **Put on every page** repeats it at the same place on all other pages, which is handy for initials.
You can also paste a copied image with Ctrl+V.

Next time, **Place signature** (Ctrl+G) picks the image you used last, at the size you used last.

**Sign with a certificate** (Ctrl+Shift+G) saves a copy with a digital signature, which shows who signed and whether the PDF was changed afterwards. The signature can show your name and the time on the page, or go into a signature field that is there already. The certificate can be:

- **a file** (`.p12` or `.pfx`) from a certificate provider. It stays where it is; Paperwright only remembers its place.
- **one you create here**, for free. It shows that the PDF has not changed since you signed. It does not prove who you are, because nobody checked your name. **…** saves a copy of it for another computer.

Paperwright asks for the password of the certificate each time and never stores it. USB keys, smart cards and online signing services do not work yet.

The time in a signature is that of your computer, which proves little. **Have an online service confirm the time** adds a time stamp (RFC 3161) from a service on the internet. It gets a fingerprint of your signature, not the PDF or your name. This is off until you choose it, and it is the only thing in Paperwright that uses the internet. The usual service is DigiCert's; you can enter another address.

When you open a signed PDF, Paperwright checks the signatures and says whether anything was changed after them. The shield button shows the details. Whether a name is confirmed depends on the issuers that your system trusts, so a valid certificate from a smaller provider can appear as not confirmed. Whether a certificate was withdrawn is not checked.
Protected PDFs cannot be signed with a certificate.

**Text** (Ctrl+T) types anywhere on a page, and **Date** places today's date. Double-click a text to change it.
**Tick** and **Cross** mark printed boxes: click every box, then press Esc. Size and colour are at the bottom left.
Text can be in any language written with Latin, Greek or Cyrillic letters. It stays searchable in the saved PDF.

**Forms**: fields that can be filled in are tinted blue. Click one to type, tick or choose, and press Tab to go to the next.
Paperwright does not run the scripts in a form, so totals are not worked out, and forms in the dynamic XFA format cannot be filled in.

**Pages** (F4) shows small pictures of all pages. Drag them to another place, turn them, or press Delete to remove them. Ctrl and Shift select several.
**Add a PDF** puts the pages of another file after the selected one; you can also drop a PDF there. The **…** menu saves the selected pages as a new file, or splits the PDF into one file per page.
Signatures, text and form values stay on their pages, and everything can be undone. Removed pages are really gone from the saved file.

**Find** (Ctrl+F) looks through all pages, whatever the capitals and accents; F3 goes to the next match. Scans have no text to find.
Drag over text to select it, double-click for a word, and press Ctrl+C to copy.

**Highlight** (Ctrl+H) marks the selected text. Without a selection it marks whatever you select next, until you press Esc.
**Comment** (Ctrl+M) writes about the selected text, or puts a note where you click. The list of comments (F6) also shows those that were in the PDF already, and there you can give the name that goes with yours.
Other PDF programs show them as normal comments.

**Print** (Ctrl+P) prints what is on the screen, saved or not.

The library is in `%APPDATA%\Paperwright\Library`, or `~/.config/Paperwright/Library` on Linux. The **…** button next to **My images** encrypts the images with a password.
It is asked for once each time the app starts, and it cannot be recovered.
Certificates you create are in the folder `Certificates` beside it, each protected with its own password.

Pictures can be PNG, JPG, BMP, GIF, WebP or TIFF, and HEIC (iPhone photos).
HEIC needs the HEIF and HEVC extensions from the Microsoft Store on Windows, and the package `libheif-plugin-libde265` (Debian, Ubuntu, Mint) or `libheif-freeworld` (Fedora, from RPM Fusion) on Linux.

If the app stops unexpectedly, it offers to put unsaved work back the next time it starts. Errors are noted in `errors.log` beside the library folder, which never leaves the computer.

If the window stays black because of a graphics driver, start it with `--software-rendering`.

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

    dotnet run --project src/Paperwright.App
    dotnet test
    dotnet publish src/Paperwright.App -c Release -r win-x64 -o dist

The last command makes `dist/Paperwright.exe`, one file that needs nothing installed.
To make the installer from it, use [NSIS](https://nsis.sourceforge.io) 3:

    makensis -DVERSION=0.7.0 installer/Paperwright.nsi

For Linux, this makes the `.deb` and `.tar.gz` packages in `dist`, and has to run on Linux:

    dotnet publish src/Paperwright.App -c Release -r linux-x64 -o dist/linux-x64
    installer/linux/build.sh 0.7.0

## Layout

- `src/Paperwright.Core`: PDF reading and writing (PDFium), image clean-up, the library, undo and saving. No user interface.
- `src/Paperwright.App`: the windows. `DocumentView` draws the pages, handles the mouse, has the text boxes for typing and forms, and selects text. `PageStrip` is the panel with small pages.
- `installer`: the Windows setup program and the Linux packages.
- `tests/Paperwright.Tests`: checks saved PDFs pixel by pixel, and drives the real windows with a simulated mouse.

### How saving works

- The original bytes are kept, and only the change is added after them (`PdfAppender`). Each image is stored once, however many pages use it.
- Text is written with Liberation Sans, and only the letters that were used are stored. Filled-in fields get a new value and a new picture of it, also in that font.
- On a page where a form field or note lies under the image, the image is added as a locked stamp or button above it.
- Highlights and comments become annotations. When you remove one that was in the PDF, it is no longer shown or listed, but its old bytes stay in the file. Do not count on this to remove something secret.
- Protected PDFs and files with a damaged structure are written by PDFium instead, which stores the existing objects again. Text becomes a picture there.
- Each result is reopened before it is written to disk. Everything must be where it was placed, form fields must have their new values, and pages are drawn and compared with the original: up to 20 of them, or all when PDFium wrote the file. If something else changed, nothing is saved.
- A certificate signature is added in the same way, after everything else (`PdfAppender.Signature`). It covers every byte of the file but itself. The result is reopened, checked and compared before it is written to disk.
- To see what changed after a signature, the file is compared with the version that was signed, object by object (`LaterChanges`). Only what another signature needs counts as harmless; anything else, also if it is merely unusual, is reported as a change.
- Each save starts from the original, so saving twice does not add anything twice.

When pages were moved, turned, removed or added, a new file is written instead (`PdfArranger`):

- Only what the remaining pages use is copied, so nothing of a removed page stays behind. Bookmarks to removed pages go too.
- The new file has no password, and certificate-based signatures in it are no longer valid. The app says so.
- Form fields of an added PDF become part of the page, and can no longer be filled in.

### How printing works

Pages are drawn at up to 300 dots per inch and sent to the printer as pictures (`PrintJob` on Windows, `CupsPrinter` on Linux), at their real size or smaller if the paper requires it.

## Contributing

[CONTRIBUTING.md](CONTRIBUTING.md) says how to report a problem, change something and release a new version.

## Licence

[MIT](LICENSE). The components it uses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
