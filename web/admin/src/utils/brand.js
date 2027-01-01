const { VITE_TITLE, VITE_TITLE_EN } = import.meta.env
const useChinese = /^zh(?:-|$)/i.test(navigator.language) || !VITE_TITLE_EN

export const brandName = useChinese ? VITE_TITLE : VITE_TITLE_EN
export const alternateName = useChinese ? VITE_TITLE_EN : VITE_TITLE
