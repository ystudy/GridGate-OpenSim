// Adds the visitor's own time after every <time data-local>: the page shows grid time, and "your time: ..." follows it,
// after the "grid time" words (.grid-time-label) when they come next. data-local-label is the words for "your time", in the
// page's language.
(function () {
    document.querySelectorAll("time[data-local]").forEach(function (el) {
        var when = new Date(el.getAttribute("datetime"));
        if (isNaN(when.getTime())) return;
        var span = document.createElement("span");
        span.className = "local-time text-body-secondary";
        span.textContent = " (" + (el.dataset.localLabel || "your time") + ": " +
            when.toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }) + ")";
        var label = el.nextElementSibling;
        (label && label.classList.contains("grid-time-label") ? label : el).after(span);
    });
})();
