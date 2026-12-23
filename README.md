# Paperwright

A Windows app for signing PDFs with an image of your signature, writing on them, filling in their forms and printing them.
Add your signature once and reuse it on any document. It places a picture; it is not a certificate-based (PAdES) signature.

## Use

1. Open a PDF, or drop it on the window.
2. Choose **Add image** and pick a photo or scan of your signature. The paper background is removed for you.
3. Click the page where it should go. Drag it to move, drag a corner to resize, drag the round handle to turn (hold Shift for steps of 15°), press Delete to remove.
4. Save. The first save suggests a new `-signed.pdf` file next to the original.

With an image selected, **Put on every page** repeats it at the same place on all other pages, which is handy for initials.
You can also paste a copied image with Ctrl+V.

Next time, **Place signature** (Ctrl+G) picks the image you used last, at the size you used last.

**Text** (Ctrl+T) types anywhere on a page, and **Date** places today's date. Double-click a text to change it.
**Tick** and **Cross** mark printed boxes: click every box, then press Esc. Size and colour are at the bottom left.
Text can be in any language written with Latin, Greek or Cyrillic letters. It stays searchable in the saved PDF.

**Forms**: fields that can be filled in are tinted blue. Click one to type, tick or choose, and press Tab to go to the next.
Paperwright does not run the scripts in a form, so totals are not worked out, and forms in the dynamic XFA format cannot be filled in.

**Print** (Ctrl+P) prints what is on the screen, saved or not.

The library is in `%APPDATA%\Paperwright\Library`. The **…** button next to **My images** encrypts the images with a password.
It is asked for once each time the app starts, and it cannot be recovered.

Pictures can be PNG, JPG, BMP, GIF, WebP or TIFF, and HEIC (iPhone photos) when Windows has the HEIF and HEVC extensions from the Microsoft Store.

If the app stops unexpectedly, it offers to put unsaved work back the next time it starts. Errors are noted in `%APPDATA%\Paperwright\errors.log`, which never leaves the computer.

If the window stays black because of a graphics driver, start it with `Paperwright.exe --software-rendering`.

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

    dotnet run --project src/Paperwright.App
    dotnet test
    dotnet publish src/Paperwright.App -c Release -r win-x64 -o dist

The last command makes `dist/Paperwright.exe`, one file that needs nothing installed.
To make the installer from it, use [NSIS](https://nsis.sourceforge.io) 3:

    makensis -DVERSION=0.4.0 installer/Paperwright.nsi

## Layout

- `src/Paperwright.Core`: PDF reading and writing (PDFium), image clean-up, the library, undo and saving. No user interface.
- `src/Paperwright.App`: the windows. `DocumentView` draws the pages, handles the mouse, and has the text boxes for typing and forms.
- `installer`: the Windows setup program.
- `tests/Paperwright.Tests`: checks saved PDFs pixel by pixel, and drives the real windows with a simulated mouse.

### How saving works

- The original bytes are kept, and only the change is added after them (`PdfAppender`). Each image is stored once, however many pages use it.
- Text is written with Liberation Sans, and only the letters that were used are stored. Filled-in fields get a new value and a new picture of it, also in that font.
- On a page where a form field or note lies under the image, the image is added as a locked stamp or button above it.
- Protected PDFs and files with a damaged structure are written by PDFium instead, which stores the existing objects again. Text becomes a picture there.
- Each result is reopened before it is written to disk. Everything must be where it was placed, form fields must have their new values, and pages are drawn and compared with the original: up to 20 of them, or all when PDFium wrote the file. If something else changed, nothing is saved.
- Each save starts from the original, so saving twice does not add anything twice.

### How printing works

Pages are drawn at up to 300 dots per inch and sent to the printer as pictures (`PrintJob`), at their real size or smaller if the paper requires it.

## Licence

[MIT](LICENSE). The components it uses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
