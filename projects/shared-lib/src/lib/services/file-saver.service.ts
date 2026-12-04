import { Injectable } from '@angular/core';

/** Hands a downloaded file to the browser's "save" flow. A service so a test can replace it. The object URL is released a second after the click. */
@Injectable({ providedIn: 'root' })
export class FileSaverService {
  save(blob: Blob, fileName: string): void {
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    // Some mobile browsers start the save after the click returns; releasing at once can leave a blank tab.
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
}
