mergeInto(LibraryManager.library, {
    BalancyErolabs_Locale: function () {
        var tag = navigator.language || "en";
        var language = tag.split("-")[0], region = "";
        try {
            var locale = new Intl.Locale(tag);
            language = locale.language;
            region = locale.region || "";
        } catch (e) {}
        var text = JSON.stringify({language: language, region: region});
        var size = lengthBytesUTF8(text) + 1;
        var ptr = _malloc(size);
        stringToUTF8(text, ptr, size);
        return ptr;
    }
});
