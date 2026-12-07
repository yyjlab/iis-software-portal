export function matchesKeyword(value, query) {
    return value.toLowerCase().includes(query.trim().toLowerCase());
}

export function createBatchSelection(tools, list, downloadUrl, onFilter) {
    const search = tools.querySelector("input");
    const all = tools.querySelector("button");
    const download = tools.querySelector("a");
    const status = tools.querySelector("[role=status]");
    const selected = new Set();
    let visible = [], limit = 0;

    function refresh(newLimit = limit) {
        limit = newLimit;
        const choices = [...list.querySelectorAll("input[data-batch-key]")];
        visible = choices.filter(choice => {
            const show = matchesKeyword(choice.dataset.batchName, search.value);
            choice.closest("li").hidden = !show;
            return show;
        });
        const available = new Set(visible.map(choice => choice.dataset.batchKey));
        for (const key of selected) if (!available.has(key)) selected.delete(key);
        for (const choice of visible) {
            choice.checked = selected.has(choice.dataset.batchKey);
            choice.disabled = !choice.checked && selected.size >= limit;
        }
        search.disabled = !choices.length && !search.value;
        tools.hidden = !choices.length && !search.value;
        const complete = visible.length > 0 && selected.size === Math.min(visible.length, limit);
        all.disabled = !visible.length || !limit;
        all.textContent = complete ? "清空选择" : visible.length > limit ? "选前 " + limit + " 项" : "全选结果";
        status.textContent = selected.size ? "已选 " + selected.size + " 项" : "";
        download.setAttribute("aria-disabled", String(selected.size < 2));
        if (selected.size >= 2) download.href = downloadUrl([...selected]);
        else download.removeAttribute("href");
        onFilter(search.value.trim(), visible.length);
    }

    search.oninput = () => refresh();
    all.onclick = () => {
        const complete = selected.size === Math.min(visible.length, limit);
        selected.clear();
        if (!complete) visible.slice(0, limit).forEach(choice => selected.add(choice.dataset.batchKey));
        refresh();
    };

    return {
        refresh,
        reset() { selected.clear(); search.value = ""; refresh(); },
        checkbox(key, name) {
            const choice = document.createElement("input");
            choice.className = "cabinet-batch-check";
            choice.type = "checkbox";
            choice.dataset.batchKey = String(key);
            choice.dataset.batchName = name;
            choice.setAttribute("aria-label", "选择 " + name);
            choice.onchange = () => {
                if (!choice.checked) selected.delete(String(key));
                else if (selected.size < limit) selected.add(String(key));
                refresh();
            };
            return choice;
        }
    };
}
