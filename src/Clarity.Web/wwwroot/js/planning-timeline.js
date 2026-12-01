export function availableWidth(id) {
    const chart = document.getElementById(id);
    if (!chart) throw new Error('Planning chart is unavailable.');
    return Math.max(0, chart.clientWidth - chart.querySelector('.rail').getBoundingClientRect().width);
}

export function scroll(id, today) {
    const chart = document.getElementById(id);
    if (!chart) throw new Error('Planning chart is unavailable.');
    const marker = chart.querySelector('[data-plan-current]');
    const rail = chart.querySelector('.rail').getBoundingClientRect().width;
    const left = today && marker
        ? marker.getBoundingClientRect().left - chart.getBoundingClientRect().left + chart.scrollLeft - rail
        : 0;
    chart.scrollTo({ left: Math.max(0, left), behavior: 'instant' });
}
