// Keeps an output log scrolled to its end, but only while the viewer is already at the end.
window.cfactoryLog = {
    follow(element) {
        if (!element) return;
        if (!element._followInit) {
            element._followInit = true;
            element._stick = true;
            element.addEventListener("scroll", () => {
                element._stick = element.scrollHeight - element.scrollTop - element.clientHeight < 8;
            });
        }
        if (element._stick) element.scrollTop = element.scrollHeight;
    }
};
