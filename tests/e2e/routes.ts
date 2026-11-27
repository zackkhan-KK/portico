/**
 * UI routes the specs navigate to. The build contract was not available when
 * these were written, so they are ASSUMED. This is the only file to change when
 * the Web workstream fixes the real routes (OPEN-ISSUES.md, "UI routes").
 */
export const ROUTES = {
  // The page and its multipart form POST share one URL: GET renders the form, POST submits it
  // (attachments travel as parts of that POST; there is no separate upload endpoint).
  publicForm: (key: string) => `/register/${key}`,
  businessSignIn: '/account/sign-in',
  businessHome: '/account',
  businessClaim: (token: string) => `/account/claim?token=${encodeURIComponent(token)}`,
  businessClaimBase: '/account/claim',
  staffSignIn: '/staff/sign-in',
  staffQueue: '/staff/submissions',
  staffSubmission: (id: string) => `/staff/submissions/${id}`,
  staffBusiness: (id: string) => `/staff/businesses/${id}`,
  staffExports: '/staff/exports',
} as const;
