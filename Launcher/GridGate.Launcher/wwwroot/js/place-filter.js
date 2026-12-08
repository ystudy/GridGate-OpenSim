// Narrows the events form's place list as the poster types in #event-place-filter: a place stays when its parcel name or
// its region's name holds the typed words. The chosen place always stays, so filtering never changes what is saved. When
// nothing matches, one greyed-out line in the words of data-none says so. Options are taken out of the list rather than
// hidden, because some browsers show hidden options anyway.
(function () {
    var box = document.getElementById("event-place-filter");
    var select = document.getElementById("event-place");
    if (!box || !select) return;

    var lead = Array.prototype.filter.call(select.children, function (el) { return el.tagName === "OPTION"; });
    var groups = Array.prototype.filter.call(select.children, function (el) { return el.tagName === "OPTGROUP"; })
        .map(function (g) { return { el: g, label: g.label.toLowerCase(), options: Array.prototype.slice.call(g.children) }; });
    var none = document.createElement("option");
    none.value = "";
    none.disabled = true;
    none.textContent = box.dataset.none || "No place matches";

    box.addEventListener("input", function () {
        var words = box.value.toLowerCase().split(/\s+/).filter(Boolean);
        var chosen = select.value;
        var found = 0;
        var parts = lead.slice();
        groups.forEach(function (g) {
            var keep = g.options.filter(function (o) {
                var text = g.label + " " + o.textContent.toLowerCase();
                var match = words.every(function (w) { return text.indexOf(w) >= 0; });
                if (match) found++;
                return match || o.value === chosen;
            });
            g.el.replaceChildren.apply(g.el, keep);
            if (keep.length) parts.push(g.el);
        });
        if (found === 0) parts.push(none);
        select.replaceChildren.apply(select, parts);
        select.value = chosen;
    });
})();
