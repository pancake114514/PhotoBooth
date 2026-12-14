import { useState } from 'react'
import Icon from './Icons'

interface Props {
  value: number
  onChange: (value: number) => void
  /** 图标尺寸（像素） */
  size?: number
}

/** 星级控件：点击第 i 颗设为 i 星；点击当前星级清除 */
function RatingStars({ value, onChange, size = 18 }: Props): React.JSX.Element {
  const [hover, setHover] = useState(0)
  return (
    <div className="stars" onMouseLeave={() => setHover(0)} role="radiogroup" aria-label="星级">
      {[1, 2, 3, 4, 5].map((i) => (
        <button
          key={i}
          type="button"
          role="radio"
          aria-checked={value === i}
          aria-label={`${i} 星`}
          className={`star${(hover || value) >= i ? ' on' : ''}`}
          title={`${i} 星`}
          onClick={() => onChange(value === i ? 0 : i)}
          onMouseEnter={() => setHover(i)}
        >
          <Icon name="star" size={size} filled />
        </button>
      ))}
    </div>
  )
}

export default RatingStars
