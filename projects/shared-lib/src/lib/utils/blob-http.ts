import { HttpErrorResponse, HttpResponse } from '@angular/common/http';
import { Observable, catchError, from, switchMap, throwError } from 'rxjs';

/**
 * With `responseType: 'blob'` even a JSON error body arrives as a Blob. This turns such a failure back into a normal
 * `HttpErrorResponse` whose `error` is the parsed body, so `apiErrorMessage` and the interceptors work as usual.
 */
export function blobErrorAsJson<T>() {
  return catchError<T, Observable<never>>((err: unknown) => {
    if (err instanceof HttpErrorResponse && err.error instanceof Blob) {
      return from(err.error.text()).pipe(
        switchMap((text) =>
          throwError(
            () =>
              new HttpErrorResponse({
                error: parseJson(text),
                status: err.status,
                statusText: err.statusText,
                url: err.url ?? undefined,
              }),
          ),
        ),
      );
    }
    return throwError(() => err);
  });
}

/** The file name from a response's Content-Disposition header, or `fallback` when there is none. */
export function fileNameFrom(res: HttpResponse<unknown>, fallback: string): string {
  const header = res.headers.get('Content-Disposition') ?? '';
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(header);
  return match?.[1] ?? fallback;
}

function parseJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return { error: text };
  }
}
