const bindings = new Map();

// Fluent Charts 5.1 exposes point.onClick in its web-component API, but not in its Blazor data model.
export async function bindHorizontal(id, keys, selected, action, dotnet) {
    const initialized = await Promise.race([
        customElements.whenDefined("fluent-horizontal-bar-chart").then(() => true),
        new Promise(resolve => setTimeout(() => resolve(false), 5000))
    ]);
    if (!initialized) throw new Error("Fluent chart did not initialize.");
    const chart = document.getElementById(id);
    if (!chart || !chart.isConnected) return;
    const series = chart.data;
    if (!Array.isArray(series) || series.length !== keys.length ||
        series.some(row => !Array.isArray(row.chartData) || row.chartData.length !== 1)) {
        throw new Error("Unexpected Fluent chart data.");
    }

    unbind(id);
    series.forEach((row, index) => {
        row.chartData[0].onClick = () => {
            dotnet.invokeMethodAsync("SelectAsync", keys[index])
                .catch(() => console.error("Chart filter action failed."));
        };
    });

    const updateAccessibility = () => {
        const bars = chart.shadowRoot?.querySelectorAll("rect.bar");
        if (!bars || bars.length !== keys.length) return;
        bars.forEach((bar, index) => {
            bar.setAttribute("role", "button");
            bar.setAttribute("aria-pressed", String(keys[index] === selected));
            const label = bar.getAttribute("aria-label") ?? "";
            if (!label.endsWith(`. ${action}`)) bar.setAttribute("aria-label", `${label}. ${action}`);
        });
    };
    if (!chart.shadowRoot) throw new Error("Fluent chart is not ready.");
    const observer = new MutationObserver(updateAccessibility);
    observer.observe(chart.shadowRoot, { childList: true, subtree: true });
    bindings.set(id, observer);
    updateAccessibility();
}

export async function bindStacked(id, keys, selectedStack, selectedSegment, action, dotnet) {
    const initialized = await Promise.race([
        customElements.whenDefined("fluent-vertical-stacked-bar-chart").then(() => true),
        new Promise(resolve => setTimeout(() => resolve(false), 5000))
    ]);
    if (!initialized) throw new Error("Fluent chart did not initialize.");
    const chart = document.getElementById(id);
    if (!chart || !chart.isConnected) return;
    const stacks = chart.data;
    if (!Array.isArray(stacks) || stacks.length !== keys.length ||
        stacks.some((stack, index) => !Array.isArray(stack.chartData) || stack.chartData.length !== keys[index].segments.length)) {
        throw new Error("Unexpected Fluent chart data.");
    }

    unbind(id);
    stacks.forEach((stack, stackIndex) => stack.chartData.forEach((point, segmentIndex) => {
        const key = keys[stackIndex];
        point.onClick = () => {
            dotnet.invokeMethodAsync("SelectAsync", key.key, key.segments[segmentIndex].key)
                .catch(() => console.error("Chart filter action failed."));
        };
    }));

    const flattened = keys.flatMap(stack => stack.segments.map(segment => ({ stack, segment })));
    const updateAccessibility = () => {
        const bars = chart.shadowRoot?.querySelectorAll("rect.bar");
        if (!bars || bars.length !== flattened.length) return;
        bars.forEach((bar, index) => {
            const key = flattened[index];
            bar.setAttribute("role", "button");
            bar.setAttribute("aria-pressed", String(key.stack.key === selectedStack && key.segment.key === selectedSegment));
            bar.setAttribute("aria-label", `${key.stack.label}. ${key.segment.label}: ${key.segment.count}. ${action}`);
        });
    };
    if (!chart.shadowRoot) throw new Error("Fluent chart is not ready.");
    const observer = new MutationObserver(updateAccessibility);
    observer.observe(chart.shadowRoot, { childList: true, subtree: true });
    bindings.set(id, observer);
    updateAccessibility();
}

export function unbind(id) {
    bindings.get(id)?.disconnect();
    bindings.delete(id);
}
