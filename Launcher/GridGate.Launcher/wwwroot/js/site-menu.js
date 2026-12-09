// The public top bar's ☰ menu (_GuestLayout) is a <details>, so it opens without a script. This is the extra: a click
// outside the open menu closes it, and so does Escape (which puts the focus back on its button), as live.js does for the
// staff side's menus. It also marks the link to the page being shown.
(function () {
    var menu = document.getElementById("site-menu");
    if (!menu) return;

    document.addEventListener("click", function (e) {
        if (menu.open && !menu.contains(e.target)) menu.open = false;
    });
    document.addEventListener("keydown", function (e) {
        if (e.key !== "Escape" || !menu.open) return;
        menu.open = false;
        menu.querySelector("summary").focus();
    });

    // "/" shows visitors the front page (SetupGate), which the menu links as /home.
    var here = window.location.pathname.replace(/\/+$/, "") || "/home";
    menu.querySelectorAll("nav a[href]").forEach(function (a) {
        var path = new URL(a.href, window.location.href).pathname.replace(/\/+$/, "") || "/";
        if (path.toLowerCase() === here.toLowerCase()) a.setAttribute("aria-current", "page");
    });
})();
