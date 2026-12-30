export function Row({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <div className="flex gap-3">
      <span className="dim w-[96px] shrink-0">{label}</span>
      {/* min-w-0, or a flex item keeps its content's width and a long path widens the page. */}
      <span className="min-w-0 flex-1">{children}</span>
    </div>
  );
}
