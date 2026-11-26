-- Lake Forest tenant configuration.
-- Everything city-specific lives HERE, never in application code.

insert into tenant (slug, name, config, branding) values (
  'lakeforest',
  'City of Lake Forest',
  '{"timezone":"America/Los_Angeles","locale":"en-US","self_service":true,"claim_flow":true}'::jsonb,
  '{"primary":"#115c47","ink":"#0b1f3a","portal_title":"Lake Forest Business Registration","support_email":"economicdevelopment@lakeforestca.gov","support_phone":"(949) 461-3567"}'::jsonb
);

insert into form_definition (tenant_id, key, version, title, is_active, schema)
select id, 'commercial_registration', 1, 'Business Registration Form', true, $json$
{
  "description": "Registration is voluntary and free. The City of Lake Forest does not issue business licenses.",
  "sections": [
    { "title": "Business information", "fields": [
      { "key": "legal_name",    "label": "Legal business name", "type": "text",   "required": true, "maps_to": "business.legal_name" },
      { "key": "dba",           "label": "Doing business as (if different)", "type": "text", "required": false, "maps_to": "business.dba" },
      { "key": "business_type", "label": "Type of business", "type": "select", "required": true,
        "options": ["Retail","Restaurant or food service","Professional services","Medical or health","Manufacturing","Construction or trades","Technology","Nonprofit","Other"] },
      { "key": "start_date",    "label": "Date business started in Lake Forest", "type": "date", "required": false },
      { "key": "employees",     "label": "Number of employees", "type": "number", "required": false, "min": 0 }
    ]},
    { "title": "Location", "fields": [
      { "key": "address_line1", "label": "Street address", "type": "text", "required": true, "maps_to": "business.address_line1" },
      { "key": "address_line2", "label": "Suite or unit",  "type": "text", "required": false, "maps_to": "business.address_line2" },
      { "key": "city",          "label": "City",           "type": "text", "required": true, "default": "Lake Forest", "maps_to": "business.city" },
      { "key": "state",         "label": "State",          "type": "text", "required": true, "default": "CA", "maps_to": "business.state" },
      { "key": "postal_code",   "label": "ZIP code",       "type": "text", "required": true, "maps_to": "business.postal_code" }
    ]},
    { "title": "Contact", "fields": [
      { "key": "contact_name",  "label": "Contact name",  "type": "text",  "required": true,  "maps_to": "business.contact_name" },
      { "key": "contact_email", "label": "Email",         "type": "email", "required": true,  "maps_to": "business.contact_email",
        "help": "We use this to send your confirmation and to invite you to manage your registration." },
      { "key": "contact_phone", "label": "Phone",         "type": "phone", "required": false, "maps_to": "business.contact_phone" },
      { "key": "website",       "label": "Website",       "type": "url",   "required": false, "maps_to": "business.website" }
    ]},
    { "title": "Supporting documents", "fields": [
      { "key": "documents", "label": "Attach any supporting documents", "type": "file_multi", "required": false,
        "accept": ["application/pdf","image/jpeg","image/png","application/vnd.openxmlformats-officedocument.wordprocessingml.document"],
        "max_files": 5, "max_bytes": 10485760 }
    ]},
    { "title": "Stay informed", "fields": [
      { "key": "newsletter", "label": "Send me the In Business newsletter and invitations to free seminars and workshops", "type": "checkbox", "required": false, "default": true }
    ]}
  ],
  "statuses": [
    { "key": "submitted",  "label": "Received" },
    { "key": "in_review",  "label": "In review" },
    { "key": "needs_info", "label": "More information needed" },
    { "key": "accepted",   "label": "Registered" },
    { "key": "declined",   "label": "Closed" }
  ]
}
$json$::jsonb
from tenant where slug = 'lakeforest';

insert into form_definition (tenant_id, key, version, title, is_active, schema)
select id, 'home_occupancy', 1, 'Home Occupancy Self-Certification', true, $json$
{
  "description": "For home-based businesses. On acceptance the City issues a business registration letter. This is not a business license.",
  "sections": [
    { "title": "Business information", "fields": [
      { "key": "legal_name",    "label": "Business name", "type": "text", "required": true, "maps_to": "business.legal_name" },
      { "key": "business_type", "label": "Type of business", "type": "text", "required": true }
    ]},
    { "title": "Home location", "fields": [
      { "key": "address_line1", "label": "Home address", "type": "text", "required": true, "maps_to": "business.address_line1" },
      { "key": "city",          "label": "City",     "type": "text", "required": true, "default": "Lake Forest", "maps_to": "business.city" },
      { "key": "postal_code",   "label": "ZIP code", "type": "text", "required": true, "maps_to": "business.postal_code" }
    ]},
    { "title": "Contact", "fields": [
      { "key": "contact_name",  "label": "Your name", "type": "text",  "required": true, "maps_to": "business.contact_name" },
      { "key": "contact_email", "label": "Email",     "type": "email", "required": true, "maps_to": "business.contact_email" },
      { "key": "contact_phone", "label": "Phone",     "type": "phone", "required": false, "maps_to": "business.contact_phone" }
    ]},
    { "title": "Self-certification", "fields": [
      { "key": "cert_no_employees",  "label": "No employees other than residents of the home work at this location", "type": "checkbox", "required": true },
      { "key": "cert_no_signage",    "label": "There is no exterior signage or display", "type": "checkbox", "required": true },
      { "key": "cert_no_customers",  "label": "The business does not generate customer traffic to the home", "type": "checkbox", "required": true },
      { "key": "cert_ordinance",     "label": "I have reviewed the City's Home Occupation ordinance and my business complies with it", "type": "checkbox", "required": true }
    ]}
  ],
  "statuses": [
    { "key": "submitted",  "label": "Received" },
    { "key": "in_review",  "label": "In review" },
    { "key": "needs_info", "label": "More information needed" },
    { "key": "accepted",   "label": "Certified — letter issued" },
    { "key": "declined",   "label": "Closed" }
  ],
  "on_accepted": { "generate_document": "business_registration_letter" }
}
$json$::jsonb
from tenant where slug = 'lakeforest';
