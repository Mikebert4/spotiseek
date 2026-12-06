function cancelledError() {
  const error = new Error("Download batch cancelled.");
  error.code = "CANCELLED";
  return error;
}

function throwIfCancelled(signal) { if (signal && signal.aborted) throw cancelledError(); }

function abortable(promise, signal) {
  if (!signal) return promise;
  return new Promise((resolve, reject) => {
    const abort = () => { signal.removeEventListener("abort", abort); reject(cancelledError()); };
    signal.addEventListener("abort", abort, { once: true });
    promise.then(value => { signal.removeEventListener("abort", abort); resolve(value); }, error => { signal.removeEventListener("abort", abort); reject(error); });
    if (signal.aborted) abort();
  });
}

module.exports = { cancelledError, throwIfCancelled, abortable };
