import { useEffect, useMemo, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '../../http';
import { Modal, Field, TextInput, Select, Textarea, Switch, Spinner, ErrorNote, useToast, inputHints, focusFirstInvalid, apiFieldErrors } from '../../components/kit';
import { devicesApi, type DeviceInput, type DeviceRow, type Kind, type Options } from './api';

type Errors = Record<string, string>;

const MODE_LABELS: Record<string, string> = {
  Normal: 'Normal (UniFi + ping)',
  PingOnly: 'Ping only',
  PortOnly: 'TCP port only',
  PingAndPort: 'Ping + TCP port',
  HttpOnly: 'HTTP only',
  PingAndHttp: 'Ping + HTTP',
};
const usesPort = (m: string) => m === 'PortOnly' || m === 'PingAndPort';
const usesHttp = (m: string) => m === 'HttpOnly' || m === 'PingAndHttp';

interface FormState {
  name: string; clientTypeId: string; hostDeviceId: string;
  isProxmoxHost: boolean; proxmoxInstanceId: string; proxmoxNodeIdentifier: string;
  isTopologyRoot: boolean; isCritical: boolean;
  assetNumber: string; hostname: string; ipAddress: string; macAddress: string;
  isStatusTracked: boolean; ignoreOffline: boolean;
  monitorMode: string; monitorPort: string; monitorUseHttps: boolean; monitorHttpPath: string;
  manualUpstreamDeviceId: string; locationId: string; rackId: string; rackUPosition: string; rackUSize: string;
  manufacturer: string; model: string; operatingSystem: string;
  source: string; usedNew: string; sourceDate: string;
  accessLink: string; accessCategoryId: string; description: string;
}

const s = (v: string | number | null | undefined) => (v === null || v === undefined ? '' : String(v));
const num = (v: string) => (v.trim() === '' ? null : Number(v));
const txt = (v: string) => (v.trim() === '' ? null : v.trim());

export interface Prefill { ip?: string; hostname?: string; mac?: string }

function blank(p: Prefill = {}): FormState {
  const host = (p.hostname ?? '').trim();
  return {
    name: host && !/^\d+(\.\d+){3}$/.test(host) ? host.split('.')[0] : '', clientTypeId: '', hostDeviceId: '', isProxmoxHost: false, proxmoxInstanceId: '', proxmoxNodeIdentifier: '',
    isTopologyRoot: false, isCritical: false, assetNumber: '', hostname: host, ipAddress: p.ip ?? '', macAddress: p.mac ?? '',
    isStatusTracked: true, ignoreOffline: false, monitorMode: 'Normal', monitorPort: '', monitorUseHttps: false, monitorHttpPath: '/',
    manualUpstreamDeviceId: '', locationId: '', rackId: '', rackUPosition: '', rackUSize: '',
    manufacturer: '', model: '', operatingSystem: '', source: '', usedNew: '', sourceDate: '',
    accessLink: '', accessCategoryId: '', description: '',
  };
}

function fromRow(d: DeviceRow, o: Options): FormState {
  // Older rows only carry the free-text location; match it to a location record like the classic dialog did.
  let locationId = d.locationId;
  if (locationId === null && d.location) {
    locationId = o.locations.find((l) => l.name.toLowerCase() === d.location!.trim().toLowerCase())?.id ?? null;
  }
  return {
    name: d.name, clientTypeId: s(d.clientTypeId), hostDeviceId: d.hostDeviceId === d.id ? '' : s(d.hostDeviceId),
    isProxmoxHost: d.isProxmoxHost, proxmoxInstanceId: s(d.proxmoxInstanceId), proxmoxNodeIdentifier: s(d.proxmoxNodeIdentifier),
    isTopologyRoot: d.isTopologyRoot, isCritical: d.isCritical, assetNumber: s(d.assetNumber), hostname: s(d.hostname),
    ipAddress: s(d.ipAddress), macAddress: s(d.macAddress), isStatusTracked: d.isStatusTracked, ignoreOffline: d.ignoreOffline,
    monitorMode: d.monitorMode, monitorPort: s(d.monitorPort), monitorUseHttps: d.monitorUseHttps, monitorHttpPath: s(d.monitorHttpPath) || '/',
    manualUpstreamDeviceId: s(d.manualUpstreamDeviceId), locationId: s(locationId), rackId: s(d.rackId),
    rackUPosition: s(d.rackUPosition), rackUSize: s(d.rackUSize),
    manufacturer: s(d.manufacturer), model: s(d.model), operatingSystem: s(d.operatingSystem),
    source: s(d.source), usedNew: s(d.usedNew), sourceDate: s(d.sourceDateText),
    accessLink: s(d.accessLink), accessCategoryId: s(d.accessCategoryId), description: s(d.description),
  };
}

function toInput(f: FormState, kind?: Kind): DeviceInput {
  return {
    kind, name: f.name.trim(), clientTypeId: num(f.clientTypeId), hostDeviceId: num(f.hostDeviceId),
    isProxmoxHost: f.isProxmoxHost, proxmoxInstanceId: f.isProxmoxHost ? num(f.proxmoxInstanceId) : null,
    proxmoxNodeIdentifier: f.isProxmoxHost ? txt(f.proxmoxNodeIdentifier) : null,
    isTopologyRoot: f.isTopologyRoot, isCritical: f.isCritical,
    assetNumber: txt(f.assetNumber), hostname: txt(f.hostname), ipAddress: txt(f.ipAddress), macAddress: txt(f.macAddress),
    isStatusTracked: f.isStatusTracked, ignoreOffline: f.ignoreOffline,
    monitorMode: f.monitorMode, monitorPort: num(f.monitorPort), monitorUseHttps: f.monitorUseHttps, monitorHttpPath: txt(f.monitorHttpPath),
    manualUpstreamDeviceId: f.isTopologyRoot ? null : num(f.manualUpstreamDeviceId), locationId: num(f.locationId),
    rackId: num(f.rackId), rackUPosition: num(f.rackUPosition), rackUSize: num(f.rackUSize),
    manufacturer: txt(f.manufacturer), model: txt(f.model), operatingSystem: txt(f.operatingSystem),
    source: txt(f.source), usedNew: txt(f.usedNew), sourceDate: txt(f.sourceDate),
    accessLink: txt(f.accessLink), accessCategoryId: num(f.accessCategoryId), description: txt(f.description),
  };
}

/* ---------- IP / MAC rules, mirroring Netipam/Helpers/DeviceRules.cs and IpCidr.TryParseIPv4 ---------- */
const plainNum = (t: string) => /^(0|[1-9]\d{0,2})$/.test(t);
/** Strict dotted quad (no ports, text or leading zeros) as an unsigned number, or null. */
export function parseIpv4(text: string): number | null {
  const parts = text.trim().split('.');
  if (parts.length !== 4 || !parts.every(plainNum)) return null;
  const o = parts.map(Number);
  if (o.some((n) => n > 255)) return null;
  return ((o[0] * 256 + o[1]) * 256 + o[2]) * 256 + o[3];
}
/** aa:bb:cc:dd:ee:ff, or null. Accepts ':' / '-' pairs, Cisco dotted quads and bare 12 hex digits. */
export function canonicalMac(text: string): string | null {
  const t = text.trim().toLowerCase();
  const sep = [...t].find((c) => c === ':' || c === '-' || c === '.');
  const parts = sep ? t.split(sep) : [t];
  const shapeOk = !sep ? t.length === 12 : sep === '.' ? parts.length === 3 && parts.every((p) => p.length === 4) : parts.length === 6 && parts.every((p) => p.length === 2);
  const hex = parts.join('');
  if (!shapeOk || !/^[0-9a-f]{12}$/.test(hex)) return null;
  return hex.match(/../g)!.join(':');
}
function networkOrBroadcast(ip: number, subnets: Options['subnets']): string | null {
  for (const s of subnets) {
    const [net, pre] = s.cidr.split('/');
    const n = parseIpv4(net ?? '');
    const p = Number(pre);
    if (n === null || !Number.isInteger(p) || p < 0 || p > 30) continue; // /31 and /32 have no network/broadcast
    const size = 2 ** (32 - p);
    const start = Math.floor(n / size) * size;
    if (ip === start) return `This is the network address of ${s.cidr}.`;
    if (ip === start + size - 1) return `This is the broadcast address of ${s.cidr}.`;
  }
  return null;
}

/** Fields shown in the collapsed "More details" section. */
const MORE_FIELDS: (keyof FormState)[] = [
  'assetNumber', 'isCritical', 'isTopologyRoot', 'manualUpstreamDeviceId', 'hostDeviceId', 'isProxmoxHost', 'proxmoxInstanceId', 'proxmoxNodeIdentifier',
  'isStatusTracked', 'ignoreOffline', 'monitorMode', 'monitorPort', 'monitorUseHttps', 'monitorHttpPath',
  'locationId', 'rackId', 'rackUPosition', 'rackUSize', 'manufacturer', 'model', 'operatingSystem', 'source', 'usedNew', 'sourceDate',
  'accessLink', 'accessCategoryId', 'description',
];
const MORE_KEYS = new Set<string>(MORE_FIELDS);
const DEFAULTS = blank();
const moreHasValues = (f: FormState) => MORE_FIELDS.some((k) => f[k] !== DEFAULTS[k]);

function validate(f: FormState, ctx: { original?: FormState; needType: boolean; subnets: Options['subnets'] }): Errors {
  const e: Errors = {};
  if (!f.name.trim()) e.name = 'Name is required.';
  if (ctx.needType && !f.clientTypeId) e.clientTypeId = 'Choose a device type. Without one, this is saved as a client.';
  // IP and MAC are checked only when new or changed, like the server: an old record with a bad value must still save.
  const ip = f.ipAddress.trim();
  if (ip && ip !== (ctx.original?.ipAddress.trim() ?? '')) {
    const n = parseIpv4(ip);
    if (n === null) e.ipAddress = /:\d+$/.test(ip)
      ? 'Leave out the port. Ports belong in the monitor port or access link.'
      : 'Enter a plain IPv4 address such as 192.168.1.10 (no port, text or leading zeros).';
    else {
      const nb = networkOrBroadcast(n, ctx.subnets);
      if (nb) e.ipAddress = nb;
    }
  }
  const mac = f.macAddress.trim();
  if (mac && mac.toLowerCase() !== (ctx.original?.macAddress.trim().toLowerCase() ?? '') && !canonicalMac(mac)) {
    e.macAddress = 'Enter a MAC address such as aa:bb:cc:dd:ee:ff.';
  }
  if (f.isProxmoxHost) {
    if (!f.proxmoxInstanceId) e.proxmoxInstanceId = 'Proxmox instance is required.';
    if (!f.proxmoxNodeIdentifier.trim()) e.proxmoxNodeIdentifier = 'Node identifier is required.';
  }
  if (usesPort(f.monitorMode) || usesHttp(f.monitorMode)) {
    const p = num(f.monitorPort);
    if (p === null) e.monitorPort = 'Port is required for this monitor mode.';
    else if (!Number.isInteger(p) || p < 1 || p > 65535) e.monitorPort = 'Port must be 1-65535.';
  }
  if (f.rackId) {
    const u = num(f.rackUPosition);
    if (u !== null && (!Number.isInteger(u) || u < 1 || u > 60)) e.rackUPosition = 'U position must be 1-60.';
    const z = num(f.rackUSize);
    if (z !== null && (!Number.isInteger(z) || z < 1 || z > 10)) e.rackUSize = 'U size must be 1-10.';
  }
  if (f.sourceDate.trim() && !/^[A-Za-z]{3}[- ]\d{4}$/.test(f.sourceDate.trim())) e.sourceDate = 'Use format like Aug-2025.';
  return e;
}

export interface DeviceFormProps {
  /** Existing row to edit; omit to create. */
  device?: DeviceRow;
  /** When creating: device (device types only) or client. */
  kind: Kind;
  /** Values to start a new record with (e.g. from a scan or a free IP). */
  prefill?: Prefill;
  onClose: () => void;
  onSaved: (id: number) => void;
}

export default function DeviceForm({ device, kind, prefill, onClose, onSaved }: DeviceFormProps) {
  const qc = useQueryClient();
  const toast = useToast();
  const opts = useQuery({ queryKey: ['devices', 'options'], queryFn: devicesApi.options, staleTime: 30_000 });
  const editing = !!device;
  const [dirty, setDirty] = useState(false);

  return (
    <Modal title={editing ? `Edit ${device!.isDevice ? 'device' : 'client'}` : kind === 'device' ? 'Add device' : 'Add client'} onClose={onClose} wide dirty={dirty}>
      {opts.isLoading && <Spinner />}
      {opts.error && <ErrorNote error={opts.error} />}
      {opts.data && (
        <FormBody
          o={opts.data} device={device} kind={kind} prefill={prefill} onClose={onClose} onDirty={setDirty}
          save={async (input) => {
            const r = editing ? await devicesApi.update(device!.id, input) : await devicesApi.create(input);
            // Subnet maps, dashboards and alerts all show this address: refresh everything, the device list first.
            await qc.invalidateQueries({ queryKey: ['devices'] });
            qc.invalidateQueries();
            toast(editing ? `Saved '${input.name}'.` : `Added '${input.name}'.`);
            setDirty(false);
            onSaved(r.id);
          }}
        />
      )}
    </Modal>
  );
}

function FormBody({ o, device, kind, prefill, onClose, onDirty, save }: {
  o: Options; device?: DeviceRow; kind: Kind; prefill?: Prefill; onClose: () => void; onDirty: (d: boolean) => void;
  save: (input: DeviceInput) => Promise<void>;
}) {
  const editing = !!device;
  const [initial] = useState<FormState>(() => (device ? fromRow(device, o) : blank(prefill)));
  const [f, setF] = useState<FormState>(initial);
  const [errors, setErrors] = useState<Errors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [more, setMore] = useState(() => moreHasValues(initial));
  const formRef = useRef<HTMLFormElement>(null);
  const toast = useToast();
  const set = <K extends keyof FormState>(k: K, v: FormState[K]) => {
    setF((p) => ({ ...p, [k]: v }));
    if (errors[k]) setErrors((e) => { const n = { ...e }; delete n[k]; return n; });
  };
  const bind = (k: keyof FormState) => ({
    value: f[k] as string,
    onChange: (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>) => set(k, e.target.value as never),
  });

  const isDirty = useMemo(() => (Object.keys(f) as (keyof FormState)[]).some((k) => f[k] !== initial[k]), [f, initial]);
  useEffect(() => { onDirty(isDirty); }, [isDirty, onDirty]);

  const addingDevice = !editing && kind === 'device';
  const types = useMemo(() => (addingDevice ? o.clientTypes.filter((t) => t.isDevice) : o.clientTypes), [o, addingDevice]);
  const selectedType = o.clientTypes.find((t) => String(t.id) === f.clientTypeId);
  const showSource = editing ? selectedType?.isDevice === true : kind === 'device';
  const showHost = editing || kind === 'client';
  const hosts = o.hosts.filter((h) => h.id !== device?.id);
  const upstream = o.upstreamDevices.filter((u) => u.id !== device?.id);
  const typeLabel = addingDevice ? 'Device type *' : 'Client type';

  const onProxmox = (v: boolean) => {
    setF((p) => {
      const next = { ...p, isProxmoxHost: v };
      if (v) {
        const t = o.clientTypes.find((x) => x.name.trim().toLowerCase() === 'proxmox server');
        if (t) next.clientTypeId = String(t.id);
      }
      return next;
    });
  };

  const showErrors = (v: Errors) => {
    const n = Object.keys(v).length;
    setErrors(v);
    setFormError(n === 1 ? 'Fix the highlighted field.' : `Fix the ${n} highlighted fields.`);
    if (Object.keys(v).some((k) => MORE_KEYS.has(k))) setMore(true);
    focusFirstInvalid(formRef.current);
  };

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (busy) return;
    const v = validate(f, { original: editing ? initial : undefined, needType: addingDevice, subnets: o.subnets });
    setFormError(null);
    if (Object.keys(v).length) {
      showErrors(v);
      return;
    }
    setErrors({});
    setBusy(true);
    try {
      await save(toInput(f, editing ? undefined : kind));
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Save failed.';
      const server = err instanceof ApiError ? apiFieldErrors(err) : null;
      setBusy(false);
      if (server) showErrors(server);
      else { setFormError(msg); toast(msg, 'bad'); }
    }
  };

  const rackSelected = f.rackId !== '';
  const racks = o.racks;
  const moreCount = MORE_FIELDS.filter((k) => f[k] !== DEFAULTS[k]).length;

  return (
    <form ref={formRef} onSubmit={submit} noValidate className="devf">
      <fieldset disabled={busy} className="devf-set">
        <div className="form-grid devf-main">
          <Field label="Name *" error={errors.name}>
            <TextInput {...bind('name')} maxLength={200} autoComplete="off" enterKeyHint="next" />
          </Field>
          <Field label={typeLabel} error={errors.clientTypeId}>
            <Select {...bind('clientTypeId')}>
              <option value="">{addingDevice ? '- Choose a type -' : '- None -'}</option>
              {types.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
            </Select>
          </Field>
          {addingDevice && types.length === 0 && (
            <p className="span-all devf-note small">
              No device types exist yet. <Link to="/client-types">Create a client type</Link> with "Is Device?" switched on, or add this as a client.
            </p>
          )}
          <Field label="IP address" hint="Subnet is linked automatically from the IP." error={errors.ipAddress}>
            <TextInput className="mono" {...bind('ipAddress')} {...inputHints.ip} maxLength={64} placeholder="192.168.1.10" />
          </Field>
          <Field label="MAC address" error={errors.macAddress}>
            <TextInput className="mono" {...bind('macAddress')} {...inputHints.mac} maxLength={32} placeholder="aa:bb:cc:dd:ee:ff" />
          </Field>
          <Field label="Hostname" error={errors.hostname}>
            <TextInput {...bind('hostname')} {...inputHints.hostname} maxLength={255} />
          </Field>
        </div>

        <details className="devf-more" open={more} onToggle={(e) => setMore(e.currentTarget.open)}>
          <summary>
            <span>More details</span>
            <span className="muted small">{moreCount > 0 ? `${moreCount} set` : 'Location, rack, monitoring, hardware, access, notes'}</span>
          </summary>
          <div className="devf-more-body">
            <Section title="Basics">
              <Field label="Asset #" error={errors.assetNumber}><TextInput {...bind('assetNumber')} maxLength={200} /></Field>
              <Field label="Manual upstream device" hint={f.isTopologyRoot ? 'Not used for a topology root.' : 'Optional. Overrides the upstream device for topology only.'}>
                <Select {...bind('manualUpstreamDeviceId')} disabled={f.isTopologyRoot}>
                  <option value="">- None -</option>
                  {upstream.map((u) => <option key={u.id} value={u.id}>{u.label}</option>)}
                </Select>
              </Field>
              <div className="span-all devf-switches">
                <Switch checked={f.isCritical} onChange={(v) => set('isCritical', v)} label="Critical device" />
                <Switch checked={f.isTopologyRoot} onChange={(v) => set('isTopologyRoot', v)} label="Topology root" />
              </div>
            </Section>

            <Section title="Hosting">
              {showHost && (
                <Field label="Host" hint="The host this runs on (types marked as host, or Proxmox hosts).">
                  <Select {...bind('hostDeviceId')}>
                    <option value="">- None -</option>
                    {hosts.map((h) => <option key={h.id} value={h.id}>{h.label}</option>)}
                  </Select>
                </Field>
              )}
              <div className="span-all"><Switch checked={f.isProxmoxHost} onChange={onProxmox} label="Proxmox host" /></div>
              {f.isProxmoxHost && (
                <>
                  <Field label="Proxmox instance *" error={errors.proxmoxInstanceId}>
                    <Select {...bind('proxmoxInstanceId')}>
                      <option value="">- Select -</option>
                      {o.proxmoxInstances.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
                    </Select>
                  </Field>
                  <Field label="Proxmox node identifier *" hint="Exact node name in Proxmox for this host." error={errors.proxmoxNodeIdentifier}>
                    <TextInput {...bind('proxmoxNodeIdentifier')} {...inputHints.hostname} placeholder="pve-node-1" />
                  </Field>
                </>
              )}
            </Section>

            <Section title="Monitoring">
              <div className="span-all devf-switches">
                <Switch checked={f.isStatusTracked} onChange={(v) => set('isStatusTracked', v)} label="Track online status" />
                <Switch checked={f.ignoreOffline} onChange={(v) => set('ignoreOffline', v)} label="Ignore offline" />
              </div>
              {!f.isStatusTracked && <p className="muted small span-all devf-note">Untracked devices show as "not tracked" and are excluded from offline alerts and history.</p>}
              <Field label="Monitor mode" hint="Normal uses UniFi + ping. Use port/HTTP checks for host-IP containers." error={errors.monitorMode}>
                <Select {...bind('monitorMode')}>
                  {o.monitorModes.map((m) => <option key={m} value={m}>{MODE_LABELS[m] ?? m}</option>)}
                </Select>
              </Field>
              {(usesPort(f.monitorMode) || usesHttp(f.monitorMode)) && (
                <Field label="Monitor port *" error={errors.monitorPort}>
                  <TextInput type="number" min={1} max={65535} step={1} {...inputHints.numeric} {...bind('monitorPort')} />
                </Field>
              )}
              {usesHttp(f.monitorMode) && (
                <>
                  <Field label="HTTP path" error={errors.monitorHttpPath}><TextInput {...bind('monitorHttpPath')} {...inputHints.url} placeholder="/" /></Field>
                  <div className="span-all"><Switch checked={f.monitorUseHttps} onChange={(v) => set('monitorUseHttps', v)} label="Use HTTPS" /></div>
                </>
              )}
            </Section>

            <Section title="Location and rack">
              <Field label="Location" error={errors.locationId}>
                <Select {...bind('locationId')}>
                  <option value="">- None -</option>
                  {o.locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
                </Select>
              </Field>
              <Field label="Rack" error={errors.rackId}>
                <Select {...bind('rackId')}>
                  <option value="">- None -</option>
                  {racks.map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
                </Select>
              </Field>
              <Field label="Rack U position (bottom-up)" hint={rackSelected ? 'Optional. U1 is the bottom.' : 'Choose a rack first.'} error={errors.rackUPosition}>
                <TextInput type="number" min={1} max={60} step={1} {...inputHints.numeric} {...bind('rackUPosition')} disabled={!rackSelected} />
              </Field>
              <Field label="Rack U size" hint="Optional. Typical sizes: 1-4." error={errors.rackUSize}>
                <TextInput type="number" min={1} max={10} step={1} {...inputHints.numeric} {...bind('rackUSize')} disabled={!rackSelected} />
              </Field>
            </Section>

            <Section title="Hardware">
              <Field label="Manufacturer" error={errors.manufacturer}><TextInput {...bind('manufacturer')} maxLength={200} /></Field>
              <Field label="Model" error={errors.model}><TextInput {...bind('model')} maxLength={200} /></Field>
              <Field label="Operating system" error={errors.operatingSystem}><TextInput {...bind('operatingSystem')} maxLength={200} /></Field>
              {showSource && (
                <>
                  <Field label="Source" error={errors.source}><TextInput {...bind('source')} maxLength={64} /></Field>
                  <Field label="Used / New">
                    <Select {...bind('usedNew')}>
                      <option value="">- Unknown -</option>
                      <option value="New">New</option>
                      <option value="Used">Used</option>
                    </Select>
                  </Field>
                  <Field label="Source date (MMM-YYYY)" hint="Month-Year only, e.g. Aug-2025. Leave blank if unknown." error={errors.sourceDate}>
                    <TextInput {...bind('sourceDate')} placeholder="Aug-2025" autoCorrect="off" spellCheck={false} />
                  </Field>
                </>
              )}
            </Section>

            <Section title="Access and notes">
              <Field label="Access link" hint="Full URL to open this in a new tab." error={errors.accessLink}>
                <TextInput {...bind('accessLink')} {...inputHints.url} placeholder="https://device.example.com" maxLength={2048} />
              </Field>
              <Field label="Access category" hint="Optional grouping used on the Access Panel.">
                <Select {...bind('accessCategoryId')}>
                  <option value="">- None -</option>
                  {o.accessCategories.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
                </Select>
              </Field>
              <div className="span-all">
                <Field label="Notes" error={errors.description}><Textarea rows={3} {...bind('description')} maxLength={2000} /></Field>
              </div>
            </Section>
          </div>
        </details>
      </fieldset>

      <div className="devf-foot">
        {formError ? <span className="field-error devf-formerr" role="alert">{formError}</span> : <span />}
        <div className="row devf-btns">
          <button type="button" className="btn" onClick={onClose} disabled={busy}>Cancel</button>
          <button type="submit" className="btn primary" disabled={busy}>
            {busy ? 'Saving…' : editing ? 'Save changes' : kind === 'device' ? 'Add device' : 'Add client'}
          </button>
        </div>
      </div>
    </form>
  );
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <section className="devf-section">
      <h3>{title}</h3>
      <div className="form-grid">{children}</div>
    </section>
  );
}
